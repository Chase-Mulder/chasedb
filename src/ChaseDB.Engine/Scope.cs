namespace ChaseDB.Engine;

/// <summary>
/// Tracks which tables are in a query (FROM + JOINs) and where each one's
/// columns sit in the combined row. "Binding" resolves every column name in
/// the query to a fixed position once, so evaluating a row is just array indexing.
/// </summary>
public sealed class Scope
{
    public sealed record Source(string Alias, Table Table, int Offset);

    public List<Source> Sources { get; } = [];
    public int Width { get; private set; }

    public static Scope ForTable(Table table, string alias)
    {
        var scope = new Scope();
        scope.Add(table, alias);
        return scope;
    }

    public int Add(Table table, string alias)
    {
        if (Sources.Any(s => s.Alias.Equals(alias, StringComparison.OrdinalIgnoreCase)))
            throw new SqlException($"The name '{alias}' is used twice in FROM/JOIN. Give one of them an alias");
        Sources.Add(new Source(alias, table, Width));
        Width += table.Columns.Count;
        return Sources.Count - 1;
    }

    public void Bind(Expr? expr)
    {
        if (expr is null) return;
        if (expr is ColumnRef c)
        {
            Resolve(c);
            return;
        }
        foreach (var child in Evaluator.Children(expr)) Bind(child);
    }

    private void Resolve(ColumnRef c)
    {
        if (c.Table is not null)
        {
            int s = Sources.FindIndex(x => x.Alias.Equals(c.Table, StringComparison.OrdinalIgnoreCase));
            if (s < 0) s = Sources.FindIndex(x => x.Table.Name.Equals(c.Table, StringComparison.OrdinalIgnoreCase));
            if (s < 0) throw new SqlException($"Unknown table or alias '{c.Table}'");
            int col = Sources[s].Table.RequireColumn(c.Name);
            c.Source = s;
            c.Index = Sources[s].Offset + col;
            return;
        }

        int found = -1, foundCol = -1;
        for (int s = 0; s < Sources.Count; s++)
        {
            int col = Sources[s].Table.ColumnIndex(c.Name);
            if (col < 0) continue;
            if (found >= 0)
                throw new SqlException($"Column '{c.Name}' is ambiguous. Write it as {Sources[found].Alias}.{c.Name} or {Sources[s].Alias}.{c.Name}");
            found = s;
            foundCol = col;
        }
        if (found < 0)
            throw new SqlException(Sources.Count == 0
                ? $"Unknown column '{c.Name}' (there is no FROM table)"
                : $"Unknown column '{c.Name}'");
        c.Source = found;
        c.Index = Sources[found].Offset + foundCol;
    }
}
