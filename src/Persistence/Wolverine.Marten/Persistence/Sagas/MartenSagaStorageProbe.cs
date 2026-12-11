using JasperFx.Documents;
using JasperFx.Events.Documents;
using Marten;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Marten.Persistence.Sagas;

/// <summary>
///     GH-6429. Whether a saga type's document table exists in the database the session reads, asked through
///     <c>IMartenDatabase.ExistingTableFor()</c>, which reads the catalog and never applies schema. A saga type that has
///     never been stored has no table, and querying it would make Marten create one under
///     <c>AutoCreate.CreateOrUpdate</c> or fail with 42P01 under <c>AutoCreate.None</c>.
/// </summary>
internal static class MartenSagaStorageProbe
{
    public static SagaDocumentStorageProbe Probe { get; } = documentTableExistsAsync;

    private static async Task<bool> documentTableExistsAsync(IDocumentReadOperations session, Type sagaType,
        string? tenantId, CancellationToken ct)
    {
        var database = ((IQuerySession)session).Database;
        var existing = await database.ExistingTableFor(sagaType).ConfigureAwait(false);
        return existing is not null;
    }
}
