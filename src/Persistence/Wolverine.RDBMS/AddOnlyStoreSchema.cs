using Weasel.Core;

namespace Wolverine.RDBMS;

/// <summary>
///     GH-6137: the message store's schema only ever grows between Wolverine versions, so its
///     migrations must never drop what the running version does not declare.
/// </summary>
/// <remarks>
///     <para>
///     Weasel's <c>AutoCreate.CreateOrUpdate</c> drops the columns, indexes and foreign keys a table
///     model no longer declares (jasperfx#873). For the message store that turns every rollback, and
///     every older node that restarts during a rolling deployment, into a migration that strips what
///     the newer version added -- dead letter columns and their data, the GH-5498 node record index
///     -- while nodes on the newer version still depend on it. The objects a newer version adds are
///     nullable or optional, so an older version runs fine with them left in place.
///     </para>
///     <para>
///     <see cref="ITable.AddOnlyMigrations" /> (weasel#629) keeps the additions and changes and
///     withholds the drops, which Weasel logs. The database queue tables already set it
///     (<c>QueueTable</c>, <c>ScheduledMessageTable</c>). A release that really needs to remove a
///     column or an index from the store has to do so explicitly.
///     </para>
/// </remarks>
internal static class AddOnlyStoreSchema
{
    /// <summary>
    ///     Mark every table in the store's objects as add-only, and return them as an array.
    /// </summary>
    public static ISchemaObject[] AddOnly(IEnumerable<ISchemaObject> objects)
    {
        var array = objects.ToArray();
        foreach (var table in array.OfType<ITable>())
        {
            table.AddOnlyMigrations = true;
        }

        return array;
    }
}
