using JasperFx.Documents;
using Polecat;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Polecat.Persistence.Sagas;

/// <summary>
///     GH-6429. Whether a saga type's document table exists in the session's tenant database. A saga type that has never
///     been stored has no table, and querying it would make Polecat create one, or fail when schema creation is off.
/// </summary>
/// <remarks>
///     GH-6474: asked through Polecat 6.1's <c>PolecatDatabase.ExistingTableForAsync()</c> (polecat#1204), which reads the
///     catalog, never applies schema, and owns the table naming rule. This used to rebuild that rule here
///     (<c>pc_doc_</c> and the lower-cased type name in the store's schema), because Polecat 6.0 had no public API for it.
/// </remarks>
internal static class PolecatSagaStorageProbe
{
    public static SagaDocumentStorageProbe For(IDocumentStore store)
    {
        return async (session, sagaType, _, ct) =>
        {
            var tenancy = store.Options.Tenancy;
            if (tenancy is null) return true; // not built yet: let the count decide, as before

            var database = tenancy.GetDatabase(((IQuerySession)session).TenantId);
            return await database.ExistingTableForAsync(sagaType, ct).ConfigureAwait(false) != null;
        };
    }
}
