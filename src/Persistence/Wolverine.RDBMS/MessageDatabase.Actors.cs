using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Wolverine.Persistence.Sagas;

namespace Wolverine.RDBMS;

public abstract partial class MessageDatabase<T> : ISagaStateLoader
{
    /// <summary>
    ///     GH-6256. The actor tables this store creates under <c>opts.UseActors()</c>
    /// </summary>
    internal static readonly string[] ActorTableNames =
        [DatabaseConstants.ActorRemindersTableName, DatabaseConstants.ActorsTableName, DatabaseConstants.ActorLayoutsTableName];

    /// <summary>
    ///     GH-6257. The qualified name of the actor reminders table, for a document store's session to write actor
    ///     reminders into the actor's own transaction
    /// </summary>
    public string ActorRemindersFullName => QuotedTableNameFor(DatabaseConstants.ActorRemindersTableName);

    /// <summary>
    ///     GH-6256. Load one saga from the lightweight saga tables, with its version, outside of any message. Used to load
    ///     a slot's registered actors into memory when the slot starts
    /// </summary>
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Actor types are rooted by handler discovery, and the eager load only runs under Dynamic codegen paths that are not AOT-clean anyway.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "Actor types are rooted by handler discovery.")]
    public async Task<Saga?> LoadSagaAsync(Type sagaType, Type idType, object id, CancellationToken token)
    {
        var method = typeof(MessageDatabase<T>)
            .GetMethod(nameof(loadSagaAsync), BindingFlags.Instance | BindingFlags.NonPublic)!
            .MakeGenericMethod(sagaType, idType);

        return await ((Task<Saga?>)method.Invoke(this, [id, token])!).ConfigureAwait(false);
    }

    private async Task<Saga?> loadSagaAsync<TSaga, TId>(object id, CancellationToken token) where TSaga : Saga
    {
        var schema = SagaSchemaFor<TSaga, TId>();

        await using var conn = CreateConnection();
        await conn.OpenAsync(token).ConfigureAwait(false);
        try
        {
            await using var tx = await BeginLoadingActorAsync(conn, schema, token).ConfigureAwait(false);
            var saga = await schema.LoadAsync((TId)id, tx, token).ConfigureAwait(false);
            await tx.CommitAsync(token).ConfigureAwait(false);
            return saga;
        }
        finally
        {
            await conn.CloseAsync().ConfigureAwait(false);
        }
    }
}
