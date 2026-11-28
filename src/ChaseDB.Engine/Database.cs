using System.Diagnostics;

namespace ChaseDB.Engine;

/// <summary>
/// The database: holds the tables and indexes, and runs statements.
///
///   SQL text → Lexer (tokens) → Parser (syntax tree) → Planner/Executor (rows)
/// </summary>
public sealed partial class Database
{
    private readonly Dictionary<string, Table> _tables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Index> _indexes = new(StringComparer.OrdinalIgnoreCase);

    public IEnumerable<Table> Tables => _tables.Values.OrderBy(t => t.Name, StringComparer.OrdinalIgnoreCase);

    public Table GetTable(string name) =>
        _tables.TryGetValue(name, out var t) ? t : throw new SqlException($"Table '{name}' does not exist");

    public bool HasTable(string name) => _tables.ContainsKey(name);

    public bool HasIndex(string name) => _indexes.ContainsKey(name);

    /// <summary>Runs every statement in the script and returns one result per statement.</summary>
    public List<QueryResult> ExecuteScript(string sql) =>
        Parser.ParseScript(sql).Select(Execute).ToList();

    /// <summary>Runs SQL and returns the result of the last statement.</summary>
    public QueryResult Execute(string sql)
    {
        var results = ExecuteScript(sql);
        return results.Count > 0 ? results[^1] : new QueryResult { Kind = "EMPTY", Message = "Nothing to run." };
    }

    public QueryResult Execute(Statement statement)
    {
        var sw = Stopwatch.StartNew();
        long visitsBefore = TotalNodeVisits();
        var ctx = new ExecContext();

        QueryResult result = statement switch
        {
            Select s => RunSelect(s, ctx, explainOnly: false),
            Explain e => RunSelect(e.Query, ctx, explainOnly: true),
            Insert i => RunInsert(i),
            Update u => RunUpdate(u, ctx),
            Delete d => RunDelete(d, ctx),
            CreateTable c => RunCreateTable(c),
            CreateIndex c => RunCreateIndex(c),
            DropIndex d => RunDropIndex(d),
            DropTable d => RunDropTable(d),
            ShowTables => RunShowTables(),
            _ => throw new SqlException("Unsupported statement")
        };

        sw.Stop();
        result.Stats.RowsExamined = ctx.RowsExamined;
        result.Stats.IndexNodeVisits = TotalNodeVisits() - visitsBefore;
        result.Stats.ElapsedMs = sw.Elapsed.TotalMilliseconds;
        return result;
    }

    private long TotalNodeVisits() => _indexes.Values.Sum(i => i.Tree.NodeVisits);

    internal sealed class ExecContext
    {
        public long RowsExamined;
        public IndexTrace? Trace;
    }

    // ================= DDL =================

    private QueryResult RunCreateTable(CreateTable c)
    {
        if (_tables.ContainsKey(c.Name)) throw new SqlException($"Table '{c.Name}' already exists");
        if (c.Columns.Count(col => col.PrimaryKey) > 1) throw new SqlException("Only one PRIMARY KEY column is supported");
        var dupe = c.Columns.GroupBy(col => col.Name, StringComparer.OrdinalIgnoreCase).FirstOrDefault(g => g.Count() > 1);
        if (dupe is not null) throw new SqlException($"Column '{dupe.Key}' is defined twice");

        var table = new Table(c.Name, c.Columns.Select(col => new Column(col.Name, col.Type, col.NotNull)));
        var pk = c.Columns.FindIndex(col => col.PrimaryKey);
        if (pk >= 0)
        {
            string name = $"pk_{c.Name}";
            _indexes[name] = table.AddIndex(name, pk, unique: true, isPrimaryKey: true);
        }
        _tables[c.Name] = table;
        return new QueryResult { Kind = "CREATE TABLE", Message = $"Created table {c.Name}." };
    }

    private QueryResult RunCreateIndex(CreateIndex c)
    {
        if (_indexes.ContainsKey(c.Name)) throw new SqlException($"Index '{c.Name}' already exists");
        var table = GetTable(c.Table);
        int col = table.RequireColumn(c.Column);
        var index = table.AddIndex(c.Name, col, c.Unique, isPrimaryKey: false);
        _indexes[c.Name] = index;
        return new QueryResult
        {
            Kind = "CREATE INDEX",
            Message = $"Built B+ tree index {c.Name} on {table.Name}({table.Columns[col].Name}): " +
                      $"{index.Tree.KeyCount:N0} distinct keys, {index.Tree.NodeCount():N0} nodes, height {index.Tree.Height}."
        };
    }

    private QueryResult RunDropIndex(DropIndex d)
    {
        if (!_indexes.TryGetValue(d.Name, out var index)) throw new SqlException($"Index '{d.Name}' does not exist");
        if (index.IsPrimaryKey) throw new SqlException("Primary key indexes can't be dropped");
        index.Table.Indexes.Remove(index);
        _indexes.Remove(d.Name);
        return new QueryResult { Kind = "DROP INDEX", Message = $"Dropped index {d.Name}." };
    }

    private QueryResult RunDropTable(DropTable d)
    {
        var table = GetTable(d.Name);
        foreach (var index in table.Indexes) _indexes.Remove(index.Name);
        _tables.Remove(d.Name);
        return new QueryResult { Kind = "DROP TABLE", Message = $"Dropped table {table.Name}." };
    }

    private QueryResult RunShowTables()
    {
        var rows = Tables.Select(t => new object?[]
        {
            t.Name, (long)t.RowCount,
            string.Join(", ", t.Columns.Select(c => c.Name)),
            string.Join(", ", t.Indexes.Select(i => $"{i.Name}({i.ColumnName})"))
        }).ToList();
        return new QueryResult { Kind = "SHOW TABLES", Columns = ["table", "rows", "columns", "indexes"], Rows = rows };
    }

    // ================= DML =================

    private QueryResult RunInsert(Insert ins)
    {
        var table = GetTable(ins.Table);
        int[] targets = ins.Columns is null
            ? Enumerable.Range(0, table.Columns.Count).ToArray()
            : ins.Columns.Select(table.RequireColumn).ToArray();

        var empty = new Scope();
        var newRows = new List<object?[]>();
        foreach (var values in ins.Rows)
        {
            if (values.Count != targets.Length)
                throw new SqlException($"Expected {targets.Length} values but got {values.Count}");
            var row = new object?[table.Columns.Count];
            for (int i = 0; i < targets.Length; i++)
            {
                empty.Bind(values[i]);
                var col = table.Columns[targets[i]];
                row[targets[i]] = Values.Coerce(Evaluator.Eval(values[i], [], null), col.Type, col.Name);
            }
            newRows.Add(row);
        }

        // All-or-nothing: if any row fails, undo the ones already inserted.
        var inserted = new List<int>();
        try
        {
            foreach (var row in newRows) inserted.Add(table.Insert(row));
        }
        catch
        {
            foreach (var id in inserted) table.Delete(id);
            throw;
        }
        return new QueryResult
        {
            Kind = "INSERT", RowsAffected = newRows.Count,
            Message = $"Inserted {newRows.Count:N0} row{(newRows.Count == 1 ? "" : "s")} into {table.Name}."
        };
    }

    private QueryResult RunUpdate(Update upd, ExecContext ctx)
    {
        var table = GetTable(upd.Table);
        var scope = Scope.ForTable(table, table.Name);
        var sets = upd.Sets.Select(s => (Col: table.RequireColumn(s.Column), s.Value)).ToList();
        foreach (var (_, value) in sets) scope.Bind(value);

        var (ids, scanNode) = MatchingRowIds(table, scope, upd.Where, ctx);
        var newRows = new List<(int Id, object?[] Row)>();
        foreach (var id in ids)
        {
            var old = table.GetRow(id)!;
            var updated = (object?[])old.Clone();
            foreach (var (col, value) in sets)
                updated[col] = Values.Coerce(Evaluator.Eval(value, old, null), table.Columns[col].Type, table.Columns[col].Name);
            newRows.Add((id, updated));
        }

        var done = new List<(int Id, object?[] Old)>();
        try
        {
            foreach (var (id, row) in newRows)
            {
                var old = table.GetRow(id)!;
                table.Replace(id, row);
                done.Add((id, old));
            }
        }
        catch
        {
            foreach (var (id, old) in done) table.Replace(id, old);
            throw;
        }

        return new QueryResult
        {
            Kind = "UPDATE", RowsAffected = newRows.Count, Plan = new PlanNode("Update", table.Name, scanNode) { ActualRows = newRows.Count },
            IndexTrace = ctx.Trace,
            Message = $"Updated {newRows.Count:N0} row{(newRows.Count == 1 ? "" : "s")} in {table.Name}."
        };
    }

    private QueryResult RunDelete(Delete del, ExecContext ctx)
    {
        var table = GetTable(del.Table);
        var scope = Scope.ForTable(table, table.Name);
        var (ids, scanNode) = MatchingRowIds(table, scope, del.Where, ctx);
        foreach (var id in ids) table.Delete(id);
        return new QueryResult
        {
            Kind = "DELETE", RowsAffected = ids.Count, Plan = new PlanNode("Delete", table.Name, scanNode) { ActualRows = ids.Count },
            IndexTrace = ctx.Trace,
            Message = $"Deleted {ids.Count:N0} row{(ids.Count == 1 ? "" : "s")} from {table.Name}."
        };
    }

    /// <summary>Finds the rows an UPDATE/DELETE should touch, using an index when it can.</summary>
    private List<int> MatchingRowIdsCore(Table table, Scope scope, Expr? where, ExecContext ctx, out PlanNode node)
    {
        if (where is not null) scope.Bind(where);
        var path = AccessPath.Choose(table, 0, where);
        var ids = new List<int>();
        foreach (var id in path.RowIds(table, ctx))
        {
            var row = table.GetRow(id);
            if (row is null) continue;
            if (where is null || Values.IsTrue(Evaluator.Eval(where, row, null))) ids.Add(id);
        }
        node = path.Describe(table, table.Name);
        node.ActualRows = ids.Count;
        return ids;
    }

    private (List<int> Ids, PlanNode Node) MatchingRowIds(Table table, Scope scope, Expr? where, ExecContext ctx)
    {
        var ids = MatchingRowIdsCore(table, scope, where, ctx, out var node);
        return (ids, node);
    }
}
