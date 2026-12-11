using Fisher;
using JasperFx.Core.Reflection;
using JasperFx.Documents;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Fisher.Persistence.Sagas;

/// <summary>
///     GH-6429. Whether any documents of a saga type are stored for the tenant, asked through Fisher's
///     <see cref="IDocumentStoreDiagnostics" /> read, which checks that the document's table exists before it reads and
///     never applies schema (a tenant's file is looked up, not created). A saga type that has never been stored has no
///     table, and querying it would make Fisher create one in the application's SQLite file. The type is mapped first,
///     because Fisher's diagnostics only list the mappings this process has made.
/// </summary>
internal static class FisherSagaStorageProbe
{
    public static SagaDocumentStorageProbe For(IDocumentStore store)
    {
        return async (_, sagaType, tenantId, ct) =>
        {
            if (store is not IDocumentStoreDiagnostics diagnostics) return true;

            store.Options.Schema.MappingFor(sagaType);
            var page = await diagnostics.QueryDocumentsAsync(sagaType.FullNameInCode(),
                new DocumentQueryOptions(1, 1) { TenantId = tenantId }, ct).ConfigureAwait(false);
            return page.TotalCount > 0;
        };
    }
}
