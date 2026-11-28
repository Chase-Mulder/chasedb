namespace ChaseDB.Engine;

public sealed class Column(string name, ColumnType type, bool notNull)
{
    public string Name { get; } = name;
    public ColumnType Type { get; } = type;
    public bool NotNull { get; } = notNull;
}

public sealed class Index(string name, Table table, int column, bool unique, bool isPrimaryKey)
{
    public string Name { get; } = name;
    public Table Table { get; } = table;
    public int ColumnIndex { get; } = column;
    public string ColumnName => Table.Columns[ColumnIndex].Name;
    public bool Unique { get; } = unique;
    public bool IsPrimaryKey { get; } = isPrimaryKey;
    public BPlusTree Tree { get; } = new();
}

/// <summary>
/// A table is a list of rows (each row is an object?[] of column values).
/// A row id is simply its position in that list; deleted rows become null
/// so the ids of other rows never change and indexes stay valid.
/// </summary>
public sealed class Table
{
    private readonly List<object?[]?> _rows = [];

    public Table(string name, IEnumerable<Column> columns)
    {
        Name = name;
        Columns = columns.ToList();
    }

    public string Name { get; }
    public List<Column> Columns { get; }
    public List<Index> Indexes { get; } = [];
    public int RowCount { get; private set; }

    /// <summary>Total slots including deleted rows (what a full table scan must walk).</summary>
    public int SlotCount => _rows.Count;

    public int ColumnIndex(string name)
    {
        for (int i = 0; i < Columns.Count; i++)
            if (Columns[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase)) return i;
        return -1;
    }

    public int RequireColumn(string name)
    {
        int i = ColumnIndex(name);
        return i >= 0 ? i : throw new SqlException($"Table '{Name}' has no column named '{name}'");
    }

    public object?[]? GetRow(int rowId) => rowId >= 0 && rowId < _rows.Count ? _rows[rowId] : null;

    public Index? IndexOn(int column) =>
        Indexes.FirstOrDefault(i => i.ColumnIndex == column && i.IsPrimaryKey)
        ?? Indexes.FirstOrDefault(i => i.ColumnIndex == column);

    /// <summary>Validates, stores and indexes a row. Values must already be coerced.</summary>
    public int Insert(object?[] row)
    {
        Validate(row, ignoreRowId: -1);
        int id = _rows.Count;
        _rows.Add(row);
        RowCount++;
        foreach (var index in Indexes) index.Tree.Insert(row[index.ColumnIndex], id);
        return id;
    }

    public void Delete(int rowId)
    {
        var row = _rows[rowId] ?? throw new InvalidOperationException("Row already deleted");
        foreach (var index in Indexes) index.Tree.Remove(row[index.ColumnIndex], rowId);
        _rows[rowId] = null;
        RowCount--;
    }

    public void Replace(int rowId, object?[] newRow)
    {
        var old = _rows[rowId] ?? throw new InvalidOperationException("Row was deleted");
        Validate(newRow, ignoreRowId: rowId);
        foreach (var index in Indexes)
        {
            if (Values.Compare(old[index.ColumnIndex], newRow[index.ColumnIndex]) == 0) continue;
            index.Tree.Remove(old[index.ColumnIndex], rowId);
            index.Tree.Insert(newRow[index.ColumnIndex], rowId);
        }
        _rows[rowId] = newRow;
    }

    private void Validate(object?[] row, int ignoreRowId)
    {
        for (int c = 0; c < Columns.Count; c++)
            if (Columns[c].NotNull && row[c] is null)
                throw new SqlException($"Column '{Columns[c].Name}' cannot be NULL");

        foreach (var index in Indexes.Where(i => i.Unique))
        {
            var key = row[index.ColumnIndex];
            if (key is null) continue;
            var existing = index.Tree.Seek(key);
            if (existing.Any(id => id != ignoreRowId))
                throw new SqlException(index.IsPrimaryKey
                    ? $"Duplicate primary key {Values.Display(key)} in table '{Name}'"
                    : $"Duplicate value {Values.Display(key)} violates unique index '{index.Name}'");
        }
    }

    public Index AddIndex(string name, int column, bool unique, bool isPrimaryKey)
    {
        var index = new Index(name, this, column, unique, isPrimaryKey);
        for (int id = 0; id < _rows.Count; id++)
        {
            var row = _rows[id];
            if (row is null) continue;
            if (unique && row[column] is not null && index.Tree.ContainsKey(row[column]))
                throw new SqlException($"Cannot create unique index '{name}': duplicate value {Values.Display(row[column])}");
            index.Tree.Insert(row[column], id);
        }
        Indexes.Add(index);
        return index;
    }
}
