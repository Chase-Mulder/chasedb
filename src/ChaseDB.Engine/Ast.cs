namespace ChaseDB.Engine;

// ---------- Expressions ----------

public abstract class Expr
{
    public abstract override string ToString();
}

public sealed class Literal(object? value) : Expr
{
    public object? Value { get; } = value;
    public override string ToString() => Value switch
    {
        null => "NULL",
        string s => $"'{s.Replace("'", "''")}'",
        _ => Values.Text(Value)
    };
}

public sealed class ColumnRef(string? table, string name) : Expr
{
    public string? Table { get; } = table;
    public string Name { get; } = name;

    /// <summary>Filled in by the binder: position of this column in the combined row.</summary>
    public int Index { get; set; } = -1;

    /// <summary>Filled in by the binder: which FROM/JOIN source the column belongs to.</summary>
    public int Source { get; set; } = -1;

    public override string ToString() => Table is null ? Name : $"{Table}.{Name}";
}

public sealed class Binary(string op, Expr left, Expr right) : Expr
{
    public string Op { get; } = op;
    public Expr Left { get; } = left;
    public Expr Right { get; } = right;
    public override string ToString() => $"{Left} {Op} {Right}";
}

public sealed class Unary(string op, Expr operand) : Expr
{
    public string Op { get; } = op;
    public Expr Operand { get; } = operand;
    public override string ToString() => Op == "NOT" ? $"NOT {Operand}" : $"{Op}{Operand}";
}

public sealed class FuncCall(string name, List<Expr> args, bool star) : Expr
{
    public string Name { get; } = name.ToUpperInvariant();
    public List<Expr> Args { get; } = args;
    public bool Star { get; } = star;
    public bool IsAggregate => Name is "COUNT" or "SUM" or "AVG" or "MIN" or "MAX";
    public override string ToString() => Star ? $"{Name}(*)" : $"{Name}({string.Join(", ", Args)})";
}

public sealed class IsNull(Expr operand, bool negated) : Expr
{
    public Expr Operand { get; } = operand;
    public bool Negated { get; } = negated;
    public override string ToString() => $"{Operand} IS {(Negated ? "NOT " : "")}NULL";
}

public sealed class Between(Expr operand, Expr low, Expr high, bool negated) : Expr
{
    public Expr Operand { get; } = operand;
    public Expr Low { get; } = low;
    public Expr High { get; } = high;
    public bool Negated { get; } = negated;
    public override string ToString() => $"{Operand} {(Negated ? "NOT " : "")}BETWEEN {Low} AND {High}";
}

public sealed class InList(Expr operand, List<Expr> items, bool negated) : Expr
{
    public Expr Operand { get; } = operand;
    public List<Expr> Items { get; } = items;
    public bool Negated { get; } = negated;
    public override string ToString() => $"{Operand} {(Negated ? "NOT " : "")}IN ({string.Join(", ", Items)})";
}

public sealed class Like(Expr operand, Expr pattern, bool negated) : Expr
{
    public Expr Operand { get; } = operand;
    public Expr Pattern { get; } = pattern;
    public bool Negated { get; } = negated;
    public override string ToString() => $"{Operand} {(Negated ? "NOT " : "")}LIKE {Pattern}";
}

// ---------- Statements ----------

public abstract class Statement;

public sealed record ColumnDef(string Name, ColumnType Type, bool PrimaryKey, bool NotNull);

public sealed class CreateTable(string name, List<ColumnDef> columns) : Statement
{
    public string Name { get; } = name;
    public List<ColumnDef> Columns { get; } = columns;
}

public sealed class CreateIndex(string name, string table, string column, bool unique) : Statement
{
    public string Name { get; } = name;
    public string Table { get; } = table;
    public string Column { get; } = column;
    public bool Unique { get; } = unique;
}

public sealed class DropIndex(string name) : Statement
{
    public string Name { get; } = name;
}

public sealed class DropTable(string name) : Statement
{
    public string Name { get; } = name;
}

public sealed class Insert(string table, List<string>? columns, List<List<Expr>> rows) : Statement
{
    public string Table { get; } = table;
    public List<string>? Columns { get; } = columns;
    public List<List<Expr>> Rows { get; } = rows;
}

public sealed class Update(string table, List<(string Column, Expr Value)> sets, Expr? where) : Statement
{
    public string Table { get; } = table;
    public List<(string Column, Expr Value)> Sets { get; } = sets;
    public Expr? Where { get; } = where;
}

public sealed class Delete(string table, Expr? where) : Statement
{
    public string Table { get; } = table;
    public Expr? Where { get; } = where;
}

public sealed record TableSource(string Table, string Alias);

public sealed record JoinClause(TableSource Source, Expr On);

/// <summary>One item in the SELECT list. A null Expr means "*".</summary>
public sealed record SelectItem(Expr? Expr, string? Alias, string? StarTable = null)
{
    public bool IsStar => Expr is null;
}

public sealed record OrderItem(Expr Expr, bool Descending);

public sealed class Select : Statement
{
    public bool Distinct { get; set; }
    public List<SelectItem> Items { get; } = [];
    public TableSource? From { get; set; }
    public List<JoinClause> Joins { get; } = [];
    public Expr? Where { get; set; }
    public List<Expr> GroupBy { get; } = [];
    public Expr? Having { get; set; }
    public List<OrderItem> OrderBy { get; } = [];
    public long? Limit { get; set; }
}

public sealed class Explain(Select query) : Statement
{
    public Select Query { get; } = query;
}

public sealed class ShowTables : Statement;
