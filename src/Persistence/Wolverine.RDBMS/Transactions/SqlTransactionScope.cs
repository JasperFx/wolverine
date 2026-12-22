using System.ComponentModel;
using System.Data.Common;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;

namespace Wolverine.RDBMS.Transactions;

/// <summary>
/// GH-6819. The database transaction behind a message handler that takes a <see cref="DbConnection" /> or
/// <see cref="DbTransaction" /> (or a provider's own type, such as <c>NpgsqlTransaction</c> or <c>SqlTransaction</c>)
/// under <c>opts.Policies.AutoApplySqlTransactions()</c> or <see cref="SqlTransactionAttribute" />. It opens a
/// connection to the message database -- the tenant's database under database-per-tenant storage -- begins a
/// transaction and enlists it in the outbox. <see cref="CommitAsync" /> marks the incoming envelope handled in the
/// same transaction, commits, and sends the outgoing messages. Disposing it without a commit rolls everything back.
/// </summary>
/// <remarks>
/// Public only because the generated handler code calls it. Application code does not use it directly.
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public sealed class SqlTransactionScope : IAsyncDisposable, IDisposable
{
    private readonly MessageContext _context;
    private readonly IMessageDatabase _database;

    private SqlTransactionScope(MessageContext context, IMessageDatabase database, DbConnection connection,
        DbTransaction transaction)
    {
        _context = context;
        _database = database;
        Connection = connection;
        Transaction = transaction;
    }

    public DbConnection Connection { get; }
    public DbTransaction Transaction { get; }

    public static async Task<SqlTransactionScope> BeginAsync(MessageContext context, CancellationToken cancellation)
    {
        var database = await resolveDatabaseAsync(context).ConfigureAwait(false);
        var connection = await database.DataSource.OpenConnectionAsync(cancellation).ConfigureAwait(false);

        try
        {
            var transaction = await connection.BeginTransactionAsync(cancellation).ConfigureAwait(false);
            var scope = new SqlTransactionScope(context, database, connection, transaction);

            // From here on, what the handler sends is stored through this transaction
            await context.EnlistInOutboxAsync(new DatabaseEnvelopeTransaction(database, transaction))
                .ConfigureAwait(false);

            return scope;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static async ValueTask<IMessageDatabase> resolveDatabaseAsync(MessageContext context)
    {
        var storage = context.Storage ?? context.Runtime.Storage;
        if (storage is MultiTenantedMessageStore tenanted)
        {
            storage = await tenanted.GetDatabaseAsync(context.TenantId).ConfigureAwait(false);
        }

        return storage as IMessageDatabase ?? throw new InvalidOperationException(
            $"A handler that takes a {nameof(DbConnection)} or {nameof(DbTransaction)} needs Wolverine's message storage in a relational database, but the message store is {storage.GetType().FullName}");
    }

    /// <summary>
    /// The connection as the type the handler asked for
    /// </summary>
    public T ConnectionAs<T>() where T : DbConnection
    {
        return Connection as T ?? throw new InvalidOperationException(
            $"The handler asks for a {typeof(T).FullName}, but Wolverine's message database uses {Connection.GetType().FullName}");
    }

    /// <summary>
    /// The transaction as the type the handler asked for
    /// </summary>
    public T TransactionAs<T>() where T : DbTransaction
    {
        return Transaction as T ?? throw new InvalidOperationException(
            $"The handler asks for a {typeof(T).FullName}, but Wolverine's message database uses {Transaction.GetType().FullName}");
    }

    /// <summary>
    /// Marks the incoming envelope handled in this transaction, commits it and sends the outgoing messages
    /// </summary>
    /// <exception cref="DuplicateIncomingEnvelopeException">
    /// Another execution already handled this message (GH-5423, GH-6866). Nothing is committed and the envelope is
    /// discarded.
    /// </exception>
    public async Task CommitAsync(CancellationToken cancellation)
    {
        var marked = await MarkHandledInTransactionAsync(_context, _database, Connection, Transaction, cancellation)
            .ConfigureAwait(false);

        await Transaction.CommitAsync(cancellation).ConfigureAwait(false);

        // Only now that the mark is durable, or a rolled-back transaction leaves the status stale
        if (marked) _context.Envelope!.Status = EnvelopeStatus.Handled;

        await _context.FlushOutgoingMessagesFromPipelineAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Marks the incoming envelope handled in <paramref name="transaction" /> when this execution owns its inbox row
    /// in <paramref name="database" />. True when it wrote the mark, so the caller sets the envelope's status once the
    /// transaction commits.
    /// </summary>
    internal static async Task<bool> MarkHandledInTransactionAsync(MessageContext context, IMessageDatabase database,
        DbConnection connection, DbTransaction transaction, CancellationToken cancellation)
    {
        var envelope = context.Envelope;

        // No envelope or no destination: nothing a listener received. F13: a handler that rescheduled its envelope
        // handed the row back as Scheduled, so it is not this execution's to mark
        if (envelope?.Destination == null || context.HasRescheduledEnvelope) return false;

        // GH-5423: eager idempotency already wrote this execution's Handled row into the transaction. Otherwise
        // only a row in THIS database (GH-5045), and not one an earlier commit of this execution marked (GH-6051)
        if (context.EagerIdempotencyRowWritten || !envelope.WasPersistedInInbox ||
            envelope.Status == EnvelopeStatus.Handled || !envelope.InboxRowIsIn(database, context.Runtime.Storage))
        {
            return false;
        }

        var durability = context.Runtime.Options.Durability;
        var keepUntil = durability.Clock.GetUtcNow().Add(durability.KeepAfterMessageHandling);

        // Through the store, which binds for its own provider and refuses work handled elsewhere
        await database.MarkIncomingEnvelopeAsHandledInTransactionAsync(connection, transaction, envelope, keepUntil,
            cancellation).ConfigureAwait(false);

        return true;
    }

    /// <summary>
    /// Closes the connection, which rolls back a transaction that was not committed
    /// </summary>
    public ValueTask DisposeAsync()
    {
        return Connection.DisposeAsync();
    }

    public void Dispose()
    {
        Connection.Dispose();
    }
}
