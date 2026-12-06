using Weasel.Core;
using Weasel.Sqlite.Tables;

namespace Wolverine.Sqlite.Schema;

/// <summary>
/// GH-6210. The schema delta of a SQLite message store table that may gain a column whose default is not a constant,
/// such as the inbox and outbox <c>timestamp</c> columns (<c>DEFAULT (datetime('now'))</c>) that 7.0 always creates.
/// </summary>
/// <remarks>
/// <para>SQLite's <c>ALTER TABLE ... ADD COLUMN</c> refuses a default that is an expression in parentheses or one of
/// <c>CURRENT_TIME</c>, <c>CURRENT_DATE</c> and <c>CURRENT_TIMESTAMP</c> ("Cannot add a column with non-constant
/// default"), so such a column can only come in by rebuilding the table. Weasel's SQLite delta rebuilds the table for
/// the changes <c>ALTER TABLE</c> can't make, but writes this one as an <c>ALTER TABLE</c>, and the migration of every
/// 6.x SQLite store failed on the first 7.0 start.</para>
///
/// <para>This reports that change as <see cref="SchemaPatchDifference.Invalid" />, which Weasel carries out by rebuilding
/// the table in place: a new table in the model's shape, the rows copied across, the old table dropped and the new one
/// renamed, its indexes put back. The table is add-only, so the rebuild keeps any column the model doesn't declare.</para>
/// </remarks>
internal class RebuildingTableDelta : TableDelta
{
    public RebuildingTableDelta(Table expected, Table? actual) : base(expected, actual)
    {
    }

    protected override SchemaPatchDifference compare(Table expected, Table? actual)
    {
        var difference = base.compare(expected, actual);

        if (difference == SchemaPatchDifference.Update && Columns.Missing.Any(CannotBeAddedByAlterTable))
        {
            return SchemaPatchDifference.Invalid;
        }

        return difference;
    }

    internal static bool CannotBeAddedByAlterTable(TableColumn column)
    {
        var expression = column.DefaultExpression?.Trim();
        if (string.IsNullOrEmpty(expression)) return false;

        return expression.StartsWith('(') || expression.StartsWith("CURRENT_", StringComparison.OrdinalIgnoreCase);
    }
}
