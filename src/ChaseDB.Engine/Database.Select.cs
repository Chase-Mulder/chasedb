namespace ChaseDB.Engine;

public sealed partial class Database
{
    /// <summary>
    /// Runs a SELECT as a pipeline of steps, building the query plan as it goes:
    ///   find rows (scan or index) → joins → WHERE → GROUP BY → HAVING → ORDER BY → SELECT list → DISTINCT → LIMIT
    /// </summary>
    private QueryResult RunSelect(Select s, ExecContext ctx, bool explainOnly)
    {
        var scope = new Scope();
        Table? baseTable = null;
        if (s.From is not null)
        {
            baseTable = GetTable(s.From.Table);
            scope.Add(baseTable, s.From.Alias);
            foreach (var join in s.Joins) scope.Add(GetTable(join.Source.Table), join.Source.Alias);
        }

        scope.Bind(s.Where);
        foreach (var join in s.Joins) scope.Bind(join.On);
        foreach (var g in s.GroupBy) scope.Bind(g);
        scope.Bind(s.Having);
        foreach (var item in s.Items) scope.Bind(item.Expr);

        if (Evaluator.ContainsAggregate(s.Where)) throw new SqlException("Aggregates like COUNT() aren't allowed in WHERE. Use HAVING");

        // ---- 1. Find the starting rows ----
        List<object?[]> rows;
        PlanNode node;
        if (baseTable is null)
        {
            rows = [[]];
            node = new PlanNode("Constant Row", "") { ActualRows = 1 };
        }
        else
        {
            var path = AccessPath.Choose(baseTable, 0, s.Where);
            var ids = path.RowIds(baseTable, ctx);
            rows = new List<object?[]>(ids.Count);
            foreach (var id in ids) rows.Add(baseTable.GetRow(id)!);
            node = path.Describe(baseTable, s.From!.Alias);
            node.ActualRows = rows.Count;
        }

        // ---- 2. Joins ----
        for (int k = 1; k < scope.Sources.Count; k++)
            (rows, node) = RunJoin(rows, node, scope, k, s.Joins[k - 1].On, ctx);

        // ---- 3. WHERE ----
        if (s.Where is not null)
        {
            var filtered = new List<object?[]>();
            foreach (var r in rows)
                if (Values.IsTrue(Evaluator.Eval(s.Where, r, null))) filtered.Add(r);
            rows = filtered;
            node = new PlanNode("Filter", s.Where.ToString(), node) { ActualRows = rows.Count };
        }

        // ---- 4. GROUP BY / aggregates ----
        bool aggregate = s.GroupBy.Count > 0
            || s.Items.Any(i => Evaluator.ContainsAggregate(i.Expr))
            || Evaluator.ContainsAggregate(s.Having)
            || s.OrderBy.Any(o => Evaluator.ContainsAggregate(o.Expr));

        List<(object?[]? Row, List<object?[]>? Group)> units;
        if (!aggregate)
        {
            if (s.Having is not null) throw new SqlException("HAVING needs GROUP BY or an aggregate");
            units = rows.Select(r => ((object?[]?)r, (List<object?[]>?)null)).ToList();
        }
        else
        {
            units = [];
            if (s.GroupBy.Count == 0)
            {
                units.Add((rows.Count > 0 ? rows[0] : null, rows));
                node = new PlanNode("Aggregate", "", node) { ActualRows = 1 };
            }
            else
            {
                var groups = new Dictionary<string, List<object?[]>>();
                var order = new List<string>();
                foreach (var r in rows)
                {
                    string key = string.Join("\u0001", s.GroupBy.Select(g => KeyOf(Evaluator.Eval(g, r, null))));
                    if (!groups.TryGetValue(key, out var list))
                    {
                        groups[key] = list = [];
                        order.Add(key);
                    }
                    list.Add(r);
                }
                foreach (var key in order) units.Add((groups[key][0], groups[key]));
                node = new PlanNode("Hash Aggregate", "GROUP BY " + string.Join(", ", s.GroupBy), node) { ActualRows = units.Count };
            }

            if (s.Having is not null)
            {
                units = units.Where(u => Values.IsTrue(Evaluator.Eval(s.Having, u.Row, u.Group))).ToList();
                node = new PlanNode("Filter", "HAVING " + s.Having, node) { ActualRows = units.Count };
            }
        }

        // ---- 5. Work out the output columns ----
        var outputs = new List<(string Header, Expr Expr)>();
        foreach (var item in s.Items)
        {
            if (item.IsStar)
            {
                if (scope.Sources.Count == 0) throw new SqlException("SELECT * needs a FROM table");
                var sources = item.StarTable is null
                    ? scope.Sources
                    : scope.Sources.Where(x => x.Alias.Equals(item.StarTable, StringComparison.OrdinalIgnoreCase)
                                            || x.Table.Name.Equals(item.StarTable, StringComparison.OrdinalIgnoreCase)).ToList();
                if (sources.Count == 0) throw new SqlException($"Unknown table or alias '{item.StarTable}'");
                foreach (var src in sources)
                    for (int c = 0; c < src.Table.Columns.Count; c++)
                        outputs.Add((src.Table.Columns[c].Name, new ColumnRef(src.Alias, src.Table.Columns[c].Name) { Index = src.Offset + c, Source = scope.Sources.IndexOf(src) }));
            }
            else
            {
                outputs.Add((item.Alias ?? HeaderFor(item.Expr!), item.Expr!));
            }
        }

        // ---- 6. ORDER BY ----
        if (s.OrderBy.Count > 0)
        {
            var keyExprs = s.OrderBy.Select(o => ResolveOrderExpr(o.Expr, s, scope, outputs)).ToList();
            var keyed = units.Select(u => (Unit: u, Keys: keyExprs.Select(e => Evaluator.Eval(e, u.Row, u.Group)).ToArray())).ToList();
            keyed.Sort((a, b) =>
            {
                for (int i = 0; i < keyExprs.Count; i++)
                {
                    int c = Values.Compare(a.Keys[i], b.Keys[i]);
                    if (c != 0) return s.OrderBy[i].Descending ? -c : c;
                }
                return 0;
            });
            units = keyed.Select(k => k.Unit).ToList();
            node = new PlanNode("Sort", string.Join(", ", s.OrderBy.Select(o => o.Expr + (o.Descending ? " DESC" : ""))), node) { ActualRows = units.Count };
        }

        // ---- 7. SELECT list, DISTINCT, LIMIT ----
        var result = new List<object?[]>(units.Count);
        var seen = s.Distinct ? new HashSet<string>() : null;
        foreach (var u in units)
        {
            if (s.Limit is { } limit && result.Count >= limit) break;
            var outRow = new object?[outputs.Count];
            for (int i = 0; i < outputs.Count; i++) outRow[i] = Evaluator.Eval(outputs[i].Expr, u.Row, u.Group);
            if (seen is not null && !seen.Add(string.Join("\u0001", outRow.Select(KeyOf)))) continue;
            result.Add(outRow);
        }

        node = new PlanNode("Project", string.Join(", ", outputs.Select(o => o.Header)), node) { ActualRows = result.Count };
        if (s.Distinct) node = new PlanNode("Distinct", "", node) { ActualRows = result.Count };
        if (s.Limit is { } l) node = new PlanNode("Limit", l.ToString(), node) { ActualRows = result.Count };

        if (explainOnly)
        {
            return new QueryResult
            {
                Kind = "EXPLAIN", Plan = node, IndexTrace = ctx.Trace,
                Columns = ["query plan"],
                Rows = node.Lines().Select(line => new object?[] { line }).ToList()
            };
        }

        return new QueryResult
        {
            Kind = "SELECT", Plan = node, IndexTrace = ctx.Trace,
            Columns = outputs.Select(o => o.Header).ToList(),
            Rows = result
        };
    }

    /// <summary>
    /// Joins the rows so far with table number k. Picks the cheapest strategy:
    ///  • Index Nested Loop – the new table has an index on the join column: one B+ tree seek per row
    ///  • Hash Join         – equality join without an index: build a hash table once, then probe it
    ///  • Nested Loop       – anything else: compare every pair of rows
    /// </summary>
    private static (List<object?[]>, PlanNode) RunJoin(List<object?[]> left, PlanNode leftNode, Scope scope, int k, Expr on, ExecContext ctx)
    {
        var src = scope.Sources[k];
        var table = src.Table;
        int width = src.Offset + table.Columns.Count;

        // Look for "left.col = new.col" in the ON clause.
        ColumnRef? outer = null, inner = null;
        foreach (var c in Evaluator.Conjuncts(on))
        {
            if (c is not Binary { Op: "=", Left: ColumnRef a, Right: ColumnRef b }) continue;
            if (a.Source == k && b.Source < k) { inner = a; outer = b; break; }
            if (b.Source == k && a.Source < k) { inner = b; outer = a; break; }
        }

        var output = new List<object?[]>();
        void Emit(object?[] l, object?[] r)
        {
            var combined = new object?[width];
            Array.Copy(l, combined, src.Offset);
            Array.Copy(r, 0, combined, src.Offset, r.Length);
            if (Values.IsTrue(Evaluator.Eval(on, combined, null))) output.Add(combined);
        }

        string name = src.Alias.Equals(table.Name, StringComparison.OrdinalIgnoreCase) ? table.Name : $"{table.Name} AS {src.Alias}";
        PlanNode node;

        if (inner is not null && table.IndexOn(table.ColumnIndex(inner.Name)) is { } index)
        {
            long fetched = 0;
            foreach (var l in left)
            {
                var key = l[outer!.Index];
                if (key is null) continue;
                foreach (var id in index.Tree.Seek(key))
                {
                    var r = table.GetRow(id);
                    if (r is null) continue;
                    fetched++;
                    Emit(l, r);
                }
            }
            ctx.RowsExamined += fetched;
            var seekNode = new PlanNode("Index Seek", $"{name} using {index.Name} (once per outer row)") { ActualRows = fetched };
            node = new PlanNode("Index Nested Loop Join", on.ToString(), leftNode, seekNode);
        }
        else
        {
            var rightRows = new List<object?[]>(table.RowCount);
            for (int id = 0; id < table.SlotCount; id++)
                if (table.GetRow(id) is { } r) rightRows.Add(r);
            ctx.RowsExamined += rightRows.Count;
            var scanNode = new PlanNode("Seq Scan", $"{name} (reads every row)") { ActualRows = rightRows.Count };

            if (inner is not null)
            {
                int innerCol = inner.Index - src.Offset;
                var hash = new Dictionary<string, List<object?[]>>();
                foreach (var r in rightRows)
                {
                    if (r[innerCol] is null) continue;
                    string key = KeyOf(r[innerCol]);
                    if (!hash.TryGetValue(key, out var bucket)) hash[key] = bucket = [];
                    bucket.Add(r);
                }
                foreach (var l in left)
                {
                    if (l[outer!.Index] is null) continue;
                    if (hash.TryGetValue(KeyOf(l[outer.Index]), out var bucket))
                        foreach (var r in bucket) Emit(l, r);
                }
                node = new PlanNode("Hash Join", on.ToString(), leftNode, scanNode);
            }
            else
            {
                foreach (var l in left)
                    foreach (var r in rightRows) Emit(l, r);
                node = new PlanNode("Nested Loop Join", on.ToString(), leftNode, scanNode);
            }
        }

        node.ActualRows = output.Count;
        return (output, node);
    }

    /// <summary>ORDER BY can name a SELECT alias ("ORDER BY total"), repeat an expression, or use any column.</summary>
    private static Expr ResolveOrderExpr(Expr e, Select s, Scope scope, List<(string Header, Expr Expr)> outputs)
    {
        if (e is ColumnRef { Table: null } c)
        {
            var match = s.Items.FirstOrDefault(i => i.Alias is not null && i.Alias.Equals(c.Name, StringComparison.OrdinalIgnoreCase));
            if (match is not null) return match.Expr!;
        }
        if (e is Literal { Value: long position } && position >= 1 && position <= outputs.Count)
            return outputs[(int)position - 1].Expr;
        string text = e.ToString();
        var same = s.Items.FirstOrDefault(i => i.Expr is not null && i.Expr.ToString().Equals(text, StringComparison.OrdinalIgnoreCase));
        if (same is not null) return same.Expr!;
        scope.Bind(e);
        return e;
    }

    private static string HeaderFor(Expr e) => e switch
    {
        ColumnRef c => c.Name,
        FuncCall f => f.ToString().ToLowerInvariant(),
        _ => e.ToString()
    };

    /// <summary>A hashable key where 5 and 5.0 are the same value (like the = operator).</summary>
    private static string KeyOf(object? v) => v switch
    {
        null => "\u0000null",
        long l => "n" + l.ToString(System.Globalization.CultureInfo.InvariantCulture),
        double d => d == Math.Floor(d) && Math.Abs(d) < 9e15
            ? "n" + ((long)d).ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "n" + d.ToString("R", System.Globalization.CultureInfo.InvariantCulture),
        _ => "s" + v
    };
}
