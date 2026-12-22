using System.Data.Common;
using Wolverine.Persistence.Sagas;

namespace Wolverine.RDBMS.Sagas;

public class DatabaseSagaStorage<TId, TSaga> : ISagaStorage<TId, TSaga>, IDatabaseSagaStorage where TSaga : Saga
{
    private readonly DbConnection _connection;
    private readonly IDatabaseSagaSchema<TId, TSaga> _schema;
    private DbTransaction? _tx;

    public DatabaseSagaStorage(DbConnection connection, DbTransaction tx, IDatabaseSagaSchema<TId, TSaga> schema)
    {
        _connection = connection;
        _tx = tx;
        _schema = schema;
    }

    // GH-6886. What a saga handler's [SqlTransaction] joins: the saga's own connection and transaction
    DbConnection IDatabaseSagaStorage.Connection => _connection;

    DbTransaction IDatabaseSagaStorage.Transaction => _tx ?? throw new InvalidOperationException(
        $"The saga storage for {typeof(TSaga).FullName} has already committed its transaction");

    IMessageDatabase? IDatabaseSagaStorage.Database => Database;

    /// <summary>
    /// GH-6886. The message database this storage's transaction is open on
    /// </summary>
    internal IMessageDatabase? Database { get; init; }

    private Action? _afterCommit;

    void IDatabaseSagaStorage.AfterCommit(Action action) => _afterCommit += action;

    public Task InsertAsync(TSaga saga, CancellationToken cancellationToken)
    {
        return _schema.InsertAsync(saga, _tx!, cancellationToken);
    }

    public Task UpdateAsync(TSaga saga, CancellationToken cancellationToken)
    {
        return _schema.UpdateAsync(saga, _tx!, cancellationToken);
    }

    public Task DeleteAsync(TSaga saga, CancellationToken cancellationToken)
    {
        return _schema.DeleteAsync(saga, _tx!, cancellationToken);
    }

    public async Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _tx!.CommitAsync(cancellationToken);
            _tx = null;

            _afterCommit?.Invoke();
        }
        finally
        {
            await _connection.CloseAsync();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (_connection != null)
        {
            return _connection.DisposeAsync();
        }

        return new ValueTask();
    }

    public Task<TSaga?> LoadAsync(TId id, CancellationToken cancellationToken)
    {
        return _schema.LoadAsync(id, _tx!, cancellationToken);
    }
}

/// <summary>
/// GH-6886. The connection and transaction behind the lightweight saga storage, so a saga handler that takes a
/// <see cref="DbConnection" /> or <see cref="DbTransaction" /> under <c>[SqlTransaction]</c> or
/// <c>AutoApplySqlTransactions()</c> writes in the saga's own transaction
/// </summary>
internal interface IDatabaseSagaStorage
{
    DbConnection Connection { get; }
    DbTransaction Transaction { get; }
    IMessageDatabase? Database { get; }
    void AfterCommit(Action action);
}
