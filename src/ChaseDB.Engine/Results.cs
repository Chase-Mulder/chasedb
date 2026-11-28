namespace ChaseDB.Engine;

/// <summary>One step of the query plan, e.g. "Index Seek" or "Hash Join".</summary>
public sealed class PlanNode(string operation, string detail, params PlanNode[] children)
{
    public string Operation { get; } = operation;
    public string Detail { get; } = detail;
    public List<PlanNode> Children { get; } = children.ToList();

    /// <summary>How many rows this step actually produced.</summary>
    public long ActualRows { get; set; }

    public IEnumerable<string> Lines() => Lines("", "");

    private IEnumerable<string> Lines(string prefix, string childPrefix)
    {
        yield return $"{prefix}{Operation}{(Detail.Length > 0 ? "  " + Detail : "")}  (rows={ActualRows:N0})";
        for (int i = 0; i < Children.Count; i++)
        {
            bool last = i == Children.Count - 1;
            foreach (var line in Children[i].Lines(childPrefix + (last ? "└─ " : "├─ "), childPrefix + (last ? "   " : "│  ")))
                yield return line;
        }
    }

    public override string ToString() => string.Join(Environment.NewLine, Lines());
}

public sealed class QueryStats
{
    /// <summary>Rows the engine had to read from tables. The number indexes shrink.</summary>
    public long RowsExamined { get; set; }

    /// <summary>B+ tree nodes visited while using indexes.</summary>
    public long IndexNodeVisits { get; set; }

    public double ElapsedMs { get; set; }
}

public sealed record TraceKey(string Text, bool Highlight);

/// <summary>One level of a B+ tree lookup: the node visited and why.</summary>
public sealed record TraceLevel(int Depth, bool IsLeaf, int KeyCount, List<TraceKey> Keys, string Note);

/// <summary>Step-by-step record of an index lookup, used to draw the tree in the playground.</summary>
public sealed record IndexTrace(
    string IndexName, string Table, string Column, string Lookup,
    int Height, int KeyCount, int NodeCount, List<TraceLevel> Levels);

public sealed class QueryResult
{
    public string Kind { get; init; } = "";
    public List<string> Columns { get; init; } = [];
    public List<object?[]> Rows { get; init; } = [];
    public string? Message { get; init; }
    public PlanNode? Plan { get; init; }
    public IndexTrace? IndexTrace { get; init; }
    public QueryStats Stats { get; init; } = new();
    public long RowsAffected { get; init; }
    public bool IsQuery => Columns.Count > 0;
}
