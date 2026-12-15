using Fisher;
using Fisher.Storage;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Fisher.Persistence.Sagas;

/// <summary>
///     GH-6535 / GH-6540. How a Fisher store keeps a saga type's tenants apart, for the document-store saga diagnostics.
/// </summary>
/// <remarks>
///     Wolverine.Fisher keeps its messages in one SQLite message store whatever the store's tenancy, so the saga count
///     sweep only ever asks the default tenant of it. With a database file per tenant, a session without a tenant reads the
///     <c>*DEFAULT*</c> tenant's file, or the first tenant's when there is none, so that one count reported one tenant's
///     sagas as the default tenant's and left out every other tenant. The tenants are counted file by file instead.
/// </remarks>
internal static class FisherSagaTenancy
{
    // Every tenant whose data the file holds, as Fisher records them on the database (fisher#698)
    private static IEnumerable<string> tenantsOf(FisherDatabase database) => database.TenantIdsSnapshot;

    /// <summary>
    ///     GH-6535. Whether the store has a default tenant to read without naming one: a single database does, and a store
    ///     with a database per tenant does only when one of its files belongs to the <c>*DEFAULT*</c> tenant.
    /// </summary>
    public static bool HasDefaultTenant(IDocumentStore store)
        => store.Tenancy.Cardinality == DatabaseCardinality.Single ||
           tenantsOf(store.Tenancy.Default).Contains(StorageConstants.DefaultTenantId, StringComparer.OrdinalIgnoreCase);

    /// <summary>
    ///     GH-6540. A named tenant scopes a saga type's reads when the store has a database per tenant, or keeps the saga
    ///     type's documents conjoined. Otherwise a session for any tenant reads every saga.
    /// </summary>
    public static Func<Type, bool> ScopesTenants(IDocumentStore store)
        => sagaType => store.Tenancy.Cardinality != DatabaseCardinality.Single ||
                       store.Options.Schema.MappingFor(sagaType).TenancyStyle == TenancyStyle.Conjoined;

    /// <summary>
    ///     GH-6535 / GH-6579. The tenants, never the default one, whose sagas of a type the single message store does not
    ///     show. With a database file per tenant, every tenant of every file. With one file, every tenant with conjoined
    ///     documents of the saga type in it, read from the type's <c>tenant_id</c> column through Fisher's
    ///     <see cref="FisherDatabase.ListTenantIdsForAsync(Type, CancellationToken)" /> (fisher#770), which looks the table
    ///     up in the catalog and never creates it (GH-6429). Nothing for a single file whose saga type is not conjoined.
    /// </summary>
    public static SagaDocumentTenants KnownTenants(IDocumentStore store)
    {
        return async (sagaType, ct) =>
        {
            if (store.Tenancy.Cardinality == DatabaseCardinality.Single)
            {
                var conjoined = await store.Tenancy.Default.ListTenantIdsForAsync(sagaType, ct).ConfigureAwait(false);
                return withoutTheDefaultTenant(conjoined);
            }

            return withoutTheDefaultTenant(store.Tenancy.AllDatabases().SelectMany(tenantsOf));
        };
    }

    private static IReadOnlyList<string> withoutTheDefaultTenant(IEnumerable<string> tenants)
        => tenants
            .Where(x => !x.Equals(StorageConstants.DefaultTenantId, StringComparison.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
}
