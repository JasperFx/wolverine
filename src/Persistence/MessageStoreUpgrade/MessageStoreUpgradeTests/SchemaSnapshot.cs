using System.Text;

namespace MessageStoreUpgrade;

public class TableSnapshot
{
    public TableSnapshot(string name)
    {
        Name = name;
    }

    public string Name { get; }

    /// <summary>Column name to its data type, as the database reports it</summary>
    public Dictionary<string, string> Columns { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Index name to its definition, as the database reports it</summary>
    public Dictionary<string, string> Indexes { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<string> PrimaryKey { get; } = [];

    public long Rows { get; set; }
}

/// <summary>
/// GH-6209. The message store's tables, columns, indexes, primary keys and row counts, read from the database's own
/// catalog so the comparison before and after an upgrade does not depend on Wolverine or Weasel
/// </summary>
public class SchemaSnapshot
{
    public Dictionary<string, TableSnapshot> Tables { get; } = new(StringComparer.OrdinalIgnoreCase);

    public TableSnapshot this[string table] => Tables.TryGetValue(table, out var snapshot)
        ? snapshot
        : throw new KeyNotFoundException($"No table {table} in {string.Join(", ", Tables.Keys)}");

    public TableSnapshot For(string table)
    {
        if (!Tables.TryGetValue(table, out var snapshot))
        {
            snapshot = new TableSnapshot(table);
            Tables[table] = snapshot;
        }

        return snapshot;
    }

    /// <summary>
    /// Everything in this snapshot that is missing or different in <paramref name="later"/>: dropped tables, dropped or
    /// retyped columns, dropped or redefined indexes, a changed primary key
    /// </summary>
    public IReadOnlyList<string> LostOrChangedIn(SchemaSnapshot later)
    {
        var problems = new List<string>();
        foreach (var table in Tables.Values)
        {
            if (!later.Tables.TryGetValue(table.Name, out var after))
            {
                problems.Add($"table {table.Name} was dropped");
                continue;
            }

            foreach (var (column, type) in table.Columns)
            {
                if (!after.Columns.TryGetValue(column, out var newType))
                {
                    problems.Add($"column {table.Name}.{column} was dropped");
                }
                else if (!string.Equals(type, newType, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"column {table.Name}.{column} changed from {type} to {newType}");
                }
            }

            foreach (var (index, definition) in table.Indexes)
            {
                if (!after.Indexes.TryGetValue(index, out var newDefinition))
                {
                    problems.Add($"index {index} on {table.Name} was dropped");
                }
                else if (!string.Equals(definition, newDefinition, StringComparison.OrdinalIgnoreCase))
                {
                    problems.Add($"index {index} on {table.Name} changed from {definition} to {newDefinition}");
                }
            }

            if (!table.PrimaryKey.SequenceEqual(after.PrimaryKey, StringComparer.OrdinalIgnoreCase))
            {
                problems.Add(
                    $"primary key of {table.Name} changed from ({string.Join(", ", table.PrimaryKey)}) to ({string.Join(", ", after.PrimaryKey)})");
            }
        }

        return problems;
    }

    /// <summary>What <paramref name="later"/> has that this snapshot does not, for the test output</summary>
    public string DescribeAdditionsIn(SchemaSnapshot later)
    {
        var builder = new StringBuilder();
        foreach (var table in later.Tables.Values.OrderBy(x => x.Name))
        {
            if (!Tables.TryGetValue(table.Name, out var before))
            {
                builder.AppendLine($"+ table {table.Name}");
                continue;
            }

            foreach (var column in table.Columns.Keys.Except(before.Columns.Keys, StringComparer.OrdinalIgnoreCase))
            {
                builder.AppendLine($"+ column {table.Name}.{column} {table.Columns[column]}");
            }

            foreach (var index in table.Indexes.Keys.Except(before.Indexes.Keys, StringComparer.OrdinalIgnoreCase))
            {
                builder.AppendLine($"+ index {index}: {table.Indexes[index]}");
            }
        }

        return builder.ToString();
    }
}
