namespace ChaseDB.Engine;

/// <summary>
/// The planner's most important decision: how to find the rows in a table.
///
///  • Seq Scan    – read every row and check the WHERE clause (always works, slow on big tables)
///  • Index Seek  – WHERE col = value, and col has an index: walk the B+ tree straight to it
///  • Index Range – WHERE col &gt; a AND col &lt;= b: walk to the start, then along the leaves
/// </summary>
internal sealed class AccessPath
{
    private enum Kind { SeqScan, Seek, Range }

    private Kind _kind = Kind.SeqScan;
    private Index? _index;
    private object? _key;
    private object? _low, _high;
    private bool _hasLow, _hasHigh, _lowInclusive, _highInclusive;
    private string _condition = "";

    public bool UsesIndex => _index is not null;

    public static AccessPath Choose(Table table, int sourceIndex, Expr? where)
    {
        var best = new AccessPath();

        // Pass 1: an equality on an indexed column is the best possible plan.
        foreach (var conjunct in Evaluator.Conjuncts(where))
        {
            if (AsComparison(conjunct, sourceIndex) is not { } cmp || cmp.Op != "=") continue;
            var index = table.IndexOn(ColumnOf(cmp.Column, table));
            if (index is null) continue;
            // Prefer a primary key / unique index (at most one match).
            if (best._index is null || (index.Unique && !best._index.Unique))
            {
                best = new AccessPath { _kind = Kind.Seek, _index = index, _key = cmp.Value, _condition = $"{index.ColumnName} = {Values.Display(cmp.Value)}" };
            }
        }
        if (best._index is not null) return best;

        // Pass 2: combine range conditions on one indexed column (price >= 10 AND price < 20).
        var ranges = new Dictionary<Index, AccessPath>();
        foreach (var conjunct in Evaluator.Conjuncts(where))
        {
            if (conjunct is Between { Negated: false, Operand: ColumnRef bc, Low: Literal lo, High: Literal hi } && bc.Source == sourceIndex
                && lo.Value is not null && hi.Value is not null
                && table.IndexOn(ColumnOf(bc, table)) is { } bIndex)
            {
                var p = GetRange(ranges, bIndex);
                p.TightenLow(lo.Value, inclusive: true);
                p.TightenHigh(hi.Value, inclusive: true);
                continue;
            }

            if (AsComparison(conjunct, sourceIndex) is not { } cmp || cmp.Op is "=" or "<>") continue;
            if (table.IndexOn(ColumnOf(cmp.Column, table)) is not { } index) continue;
            var path = GetRange(ranges, index);
            switch (cmp.Op)
            {
                case ">": path.TightenLow(cmp.Value, inclusive: false); break;
                case ">=": path.TightenLow(cmp.Value, inclusive: true); break;
                case "<": path.TightenHigh(cmp.Value, inclusive: false); break;
                case "<=": path.TightenHigh(cmp.Value, inclusive: true); break;
            }
        }
        // A range with both ends is usually more selective than an open-ended one.
        var chosen = ranges.Values.OrderByDescending(r => (r._hasLow ? 1 : 0) + (r._hasHigh ? 1 : 0)).FirstOrDefault();
        if (chosen is not null)
        {
            string col = chosen._index!.ColumnName;
            var parts = new List<string>();
            if (chosen._hasLow) parts.Add($"{col} {(chosen._lowInclusive ? ">=" : ">")} {Values.Display(chosen._low)}");
            if (chosen._hasHigh) parts.Add($"{col} {(chosen._highInclusive ? "<=" : "<")} {Values.Display(chosen._high)}");
            chosen._condition = string.Join(" AND ", parts);
            return chosen;
        }
        return best; // sequential scan
    }

    private static AccessPath GetRange(Dictionary<Index, AccessPath> ranges, Index index)
    {
        if (!ranges.TryGetValue(index, out var p))
            ranges[index] = p = new AccessPath { _kind = Kind.Range, _index = index };
        return p;
    }

    private void TightenLow(object? value, bool inclusive)
    {
        if (!_hasLow || Values.Compare(value, _low) > 0 || (Values.Compare(value, _low) == 0 && !inclusive))
        {
            _low = value; _lowInclusive = inclusive; _hasLow = true;
        }
    }

    private void TightenHigh(object? value, bool inclusive)
    {
        if (!_hasHigh || Values.Compare(value, _high) < 0 || (Values.Compare(value, _high) == 0 && !inclusive))
        {
            _high = value; _highInclusive = inclusive; _hasHigh = true;
        }
    }

    /// <summary>Column position within its own table (the binder stores the combined-row position).</summary>
    private static int ColumnOf(ColumnRef c, Table table) => table.ColumnIndex(c.Name);

    /// <summary>Matches "column op literal" (or "literal op column") for the given table.</summary>
    private static (ColumnRef Column, string Op, object? Value)? AsComparison(Expr e, int sourceIndex)
    {
        if (e is not Binary { Op: "=" or "<" or "<=" or ">" or ">=" or "<>" } b) return null;
        if (b.Left is ColumnRef lc && lc.Source == sourceIndex && b.Right is Literal { Value: not null } lr)
            return (lc, b.Op, lr.Value);
        if (b.Right is ColumnRef rc && rc.Source == sourceIndex && b.Left is Literal { Value: not null } ll)
            return (rc, Flip(b.Op), ll.Value);
        return null;
    }

    private static string Flip(string op) => op switch { "<" => ">", "<=" => ">=", ">" => "<", ">=" => "<=", _ => op };

    /// <summary>Produces the matching row ids, counting every row it reads.</summary>
    public List<int> RowIds(Table table, Database.ExecContext ctx, bool recordTrace = true)
    {
        List<int> ids;
        switch (_kind)
        {
            case Kind.Seek:
                ids = [.. _index!.Tree.Seek(_key)];
                if (recordTrace) ctx.Trace = Trace.Build(_index, Values.Display(_key), _key, isRange: false);
                break;
            case Kind.Range:
                ids = _index!.Tree.Range(_low, _lowInclusive, _high, _highInclusive, _hasLow, _hasHigh).ToList();
                if (recordTrace) ctx.Trace = Trace.Build(_index, _condition, _hasLow ? _low : null, isRange: true);
                break;
            default:
                ids = new List<int>(table.RowCount);
                for (int id = 0; id < table.SlotCount; id++)
                    if (table.GetRow(id) is not null) ids.Add(id);
                break;
        }
        ctx.RowsExamined += ids.Count;
        return ids;
    }

    public PlanNode Describe(Table table, string alias)
    {
        string name = alias.Equals(table.Name, StringComparison.OrdinalIgnoreCase) ? table.Name : $"{table.Name} AS {alias}";
        return _kind switch
        {
            Kind.Seek => new PlanNode("Index Seek", $"{name} using {_index!.Name} ({_condition})"),
            Kind.Range => new PlanNode("Index Range Scan", $"{name} using {_index!.Name} ({_condition})"),
            _ => new PlanNode("Seq Scan", $"{name} (reads every row)")
        };
    }
}
