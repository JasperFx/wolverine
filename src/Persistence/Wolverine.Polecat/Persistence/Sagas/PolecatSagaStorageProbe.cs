using System.Data.Common;
using JasperFx.Documents;
using Polecat;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Polecat.Persistence.Sagas;

/// <summary>
///     GH-6429. Whether a saga type's document table exists in the session's tenant database, asked with
///     <c>OBJECT_ID</c>, which reads the catalog and never applies schema. A saga type that has never been stored has no
///     table, and querying it would make Polecat create one, or fail when schema creation is off.
/// </summary>
/// <remarks>
///     Polecat 6 has no public API that says whether a document type's table exists, nor one that names the table (its
///     <c>DocumentMapping</c> is internal, and its document diagnostics only know the types this process has mapped). So
///     the name follows Polecat's own rule: <c>pc_doc_</c> and the lower-cased type name, in the store's schema. A saga
///     state is not a versioned aggregate projection, the one case that rule adds a suffix for.
/// </remarks>
internal static class PolecatSagaStorageProbe
{
    public static SagaDocumentStorageProbe For(IDocumentStore store)
    {
        return async (session, sagaType, _, ct) =>
        {
            var options = store.Options;
            var tenancy = options.Tenancy;
            if (tenancy is null) return true; // not built yet: let the count decide, as before

            var database = tenancy.GetDatabase(((IQuerySession)session).TenantId);
            var table = $"[{options.DatabaseSchemaName.Replace("]", "]]")}].[pc_doc_{sagaType.Name.ToLowerInvariant().Replace("]", "]]")}]";

            await using var conn = database.CreateStorageConnection();
            await conn.OpenAsync(ct).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT CASE WHEN OBJECT_ID(@table, N'U') IS NULL THEN 0 ELSE 1 END";
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = "@table";
            parameter.Value = table;
            cmd.Parameters.Add(parameter);

            var exists = Convert.ToInt32(await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false));
            return exists == 1;
        };
    }
}
