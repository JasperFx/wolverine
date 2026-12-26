using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Oracle;

// GH-6954. An actor kept in Oracle's lightweight saga tables can be loaded outside of a message, so a slot loads its
// registered actors into memory when it starts, as on the other relational stores
internal partial class OracleMessageStore : ISagaStateLoader
{
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Actor types are rooted by handler discovery, and the eager load only runs under Dynamic codegen paths that are not AOT-clean anyway.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "Actor types are rooted by handler discovery.")]
    public async Task<Saga?> LoadSagaAsync(Type sagaType, Type idType, object id, CancellationToken token)
    {
        var method = typeof(OracleMessageStore)
            .GetMethod(nameof(loadSagaAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(sagaType, idType);

        return await ((Task<Saga?>)method.Invoke(this, [id, token])!).ConfigureAwait(false);
    }

    private async Task<Saga?> loadSagaAsync<TSaga, TId>(object id, CancellationToken token) where TSaga : Saga
    {
        var schema = SagaSchemaFor<TSaga, TId>();

        await using var conn = await _dataSource.OpenConnectionAsync(token).ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync(token).ConfigureAwait(false);
        var saga = await schema.LoadAsync((TId)id, tx, token).ConfigureAwait(false);
        await tx.CommitAsync(token).ConfigureAwait(false);
        return saga;
    }
}
