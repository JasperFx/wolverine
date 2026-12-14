using System.Reflection;
using JasperFx;
using JasperFx.Descriptors;
using JasperFx.MultiTenancy;
using Polecat;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Polecat.Persistence.Sagas;

/// <summary>
///     GH-6534 / GH-6540. How a Polecat store keeps a saga type's tenants apart, for the document-store saga diagnostics.
/// </summary>
internal static class PolecatSagaTenancy
{
    // Polecat 6.1 decides a document type's tenancy in one place, StoreOptions.TenancyStyleFor(Type), which is not public.
    // Without it, the event store's tenancy style is the rule Polecat falls back on for a type with no opt-in of its own
    private static readonly MethodInfo? _tenancyStyleFor = typeof(StoreOptions).GetMethod("TenancyStyleFor",
        BindingFlags.Instance | BindingFlags.NonPublic, [typeof(Type)]);

    private static bool isConjoined(IDocumentStore store, Type sagaType)
    {
        if (_tenancyStyleFor?.Invoke(store.Options, [sagaType]) is TenancyStyle style)
        {
            return style == TenancyStyle.Conjoined;
        }

        return store.Options.Events.TenancyStyle == TenancyStyle.Conjoined;
    }

    private static bool isSingleDatabase(IDocumentStore store)
        => store.Options.Tenancy is not { } tenancy || tenancy.Cardinality == DatabaseCardinality.Single;

    /// <summary>
    ///     GH-6540. A named tenant scopes a saga type's reads when the store has a database per tenant, or keeps the saga
    ///     type's documents conjoined. Otherwise a session for any tenant reads every saga.
    /// </summary>
    public static Func<Type, bool> ScopesTenants(IDocumentStore store)
        => sagaType => !isSingleDatabase(store) || isConjoined(store, sagaType);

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
            if (store.Options.Tenancy is not { Cardinality: DatabaseCardinality.Single } tenancy) return [];
            if (!isConjoined(store, sagaType)) return [];

            var database = tenancy.GetDatabase(StorageConstants.DefaultTenantId);
            var table = await database.ExistingTableForAsync(sagaType, ct).ConfigureAwait(false);
            if (table == null) return [];

            await using var conn = database.CreateStorageConnection();
            await conn.OpenAsync(ct).ConfigureAwait(false);
            try
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText =
                    $"select distinct {StorageConstants.TenantIdColumn} from {table.QualifiedName}";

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
