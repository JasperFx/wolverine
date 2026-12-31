using System.ComponentModel;
using System.Data.Common;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS.Deduplication;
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

        // Only now that the marks are durable, or a rolled-back transaction leaves the status stale
        foreach (var envelope in marked) envelope.Status = EnvelopeStatus.Handled;

        // GH-6886. A logical deduplication claim in this transaction is kept now, before the flush that can still fail
        _onDeduplicationClaimCommitted?.Invoke();

        await _context.FlushOutgoingMessagesFromPipelineAsync().ConfigureAwait(false);
    }

    private Action? _onDeduplicationClaimCommitted;

    /// <summary>
    /// GH-6886. Claims a logical deduplication id (<c>[Deduplicated]</c>) in this transaction, so the claim commits
    /// with the handler's work and rolls back with it. Called from generated code before the handler runs.
    /// </summary>
    /// <param name="deduplicationId">The logical id</param>
    /// <param name="window">The chain's own window, or null for <see cref="DurabilitySettings.DeduplicationWindow" /></param>
    /// <param name="cancellation"></param>
    /// <returns><see langword="true" /> when this execution holds the claim, <see langword="false" /> for a duplicate</returns>
    public async Task<bool> TryClaimDeduplicationIdAsync(string deduplicationId, TimeSpan? window,
        CancellationToken cancellation)
    {
        if (_database.Deduplication is not ITransactionalDeduplicationStore store || !_database.Deduplication.Enabled)
        {
            throw new InvalidOperationException(
                $"Logical message deduplication is enabled, but the message store backing this chain does not implement it. See {nameof(IDeduplicationStore)} for the providers that do. GH-4180");
        }

        var durability = _context.Runtime.Options.Durability;
        var lifetime = window ?? durability.DeduplicationWindow;
        var claimed = await store.TryClaimAsync(Connection, Transaction, deduplicationId,
            durability.Clock.GetUtcNow().Add(lifetime), cancellation).ConfigureAwait(false);

        if (!claimed)
        {
            // Same message and level as MessageDeduplicator: a duplicate that vanishes silently is indistinguishable
            // from a message that was lost
            _context.Runtime.LoggerFactory.CreateLogger<SqlTransactionScope>().LogInformation(
                "Discarding duplicate work for logical deduplication id '{DeduplicationId}'; it was already claimed within the {Window} deduplication window",
                deduplicationId, lifetime);
        }

        return claimed;
    }

    /// <summary>
    /// GH-6886. Called from generated code once this transaction holds a logical deduplication claim:
    /// <paramref name="onCommitted" /> runs as soon as the commit carrying the claim succeeds
    /// </summary>
    public void OnDeduplicationClaimCommitted(Action onCommitted) => _onDeduplicationClaimCommitted = onCommitted;

    /// <summary>
    /// Marks the incoming envelope handled in <paramref name="transaction" /> when this execution owns its inbox row
    /// in <paramref name="database" />, and since GH-6886 every member of a batch that has its own row there. Returns
    /// the envelopes it marked, so the caller sets their status once the transaction commits.
    /// </summary>
    internal static async Task<IReadOnlyList<Envelope>> MarkHandledInTransactionAsync(MessageContext context,
        IMessageDatabase database, DbConnection connection, DbTransaction transaction, CancellationToken cancellation)
    {
        var marked = EnvelopesToMarkInTransaction(context, database);
        if (marked.Count == 0) return marked;

        var keepUntil = KeepHandledUntil(context);
        foreach (var envelope in marked)
        {
            // Through the store, which binds for its own provider and refuses work handled elsewhere
            await database.MarkIncomingEnvelopeAsHandledInTransactionAsync(connection, transaction, envelope, keepUntil,
                cancellation).ConfigureAwait(false);
        }

        return marked;
    }

    internal static DateTimeOffset KeepHandledUntil(MessageContext context)
    {
        var durability = context.Runtime.Options.Durability;
        return durability.Clock.GetUtcNow().Add(durability.KeepAfterMessageHandling);
    }

    /// <summary>
    /// The envelopes whose inbox rows in <paramref name="database" /> this execution marks handled in its own
    /// transaction: its own envelope, and since GH-6886 every member of a batch that has its own row there
    /// </summary>
    internal static IReadOnlyList<Envelope> EnvelopesToMarkInTransaction(MessageContext context,
        IMessageDatabase database)
    {
        var envelope = context.Envelope;

        // F13: a handler that rescheduled its envelope handed the row back as Scheduled, so it is not this
        // execution's to mark
        if (envelope == null || context.HasRescheduledEnvelope) return [];

        var marked = new List<Envelope>();

        // GH-5423: eager idempotency already wrote this execution's Handled row into the transaction
        if (!context.EagerIdempotencyRowWritten && isMarkable(context, database, envelope))
        {
            marked.Add(envelope);
        }

        // GH-6886. A batch has no row of its own, but each member that arrived on a durable listener has one. Marked
        // here, they commit with the batch's work, and the receiver leaves a member it finds Handled alone
        if (envelope.Batch != null)
        {
            foreach (var member in envelope.Batch)
            {
                if (isMarkable(context, database, member)) marked.Add(member);
            }
        }

        return marked;
    }

    private static bool isMarkable(MessageContext context, IMessageDatabase database, Envelope envelope)
    {
        // No destination: nothing a listener received. Otherwise only a row in THIS database (GH-5045), and not one an
        // earlier commit of this execution marked (GH-6051)
        return envelope.Destination != null && envelope.WasPersistedInInbox &&
               envelope.Status != EnvelopeStatus.Handled && envelope.InboxRowIsIn(database, context.Runtime.Storage);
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
