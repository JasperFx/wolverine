using JasperFx;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Marten;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Marten.Persistence.Sagas;

/// <summary>
///     GH-6534 / GH-6540. How a Marten store keeps a saga type's tenants apart, for the document-store saga diagnostics.
/// </summary>
internal static class MartenSagaTenancy
{
    /// <summary>
    ///     GH-6540. A named tenant scopes a saga type's reads when the store has a database per tenant, or keeps the saga
    ///     type's documents conjoined. Otherwise a session for any tenant reads every saga.
    /// </summary>
    public static Func<Type, bool> ScopesTenants(IDocumentStore store)
        => sagaType => store.Options.Tenancy.Cardinality != DatabaseCardinality.Single ||
                       store.Options.FindOrResolveDocumentType(sagaType).TenancyStyle == TenancyStyle.Conjoined;

    /// <summary>
    ///     GH-6534. Every tenant with conjoined documents of a saga type in a store's one database, read from the
    ///     document table's tenant column. Nothing for a store with a database per tenant, whose tenants the message store
    ///     tenancy already gives, or for a saga type that is not conjoined. A table that does not exist yet has no tenants,
    ///     and is looked for in the catalog rather than created (GH-6429).
    /// </summary>
    public static SagaDocumentTenants KnownTenants(IDocumentStore store)
    {
        return async (sagaType, ct) =>
        {
            if (store.Options.Tenancy.Cardinality != DatabaseCardinality.Single) return [];
            if (store.Options.FindOrResolveDocumentType(sagaType).TenancyStyle != TenancyStyle.Conjoined) return [];

            var database = store.Storage.Database;
            var table = await database.ExistingTableFor(sagaType).ConfigureAwait(false);
            if (table == null) return [];

            await using var conn = database.CreateConnection();
            await conn.OpenAsync(ct).ConfigureAwait(false);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"select distinct {StorageConstants.TenantIdColumn} from {table.Identifier.QualifiedName}";

                var tenants = new List<string>();
                await using var reader = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    if (!await reader.IsDBNullAsync(0, ct).ConfigureAwait(false)) tenants.Add(reader.GetString(0));
                }

                return tenants;
            }
            finally
            {
                await conn.CloseAsync().ConfigureAwait(false);
            }
        };
    }
}
