using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Weasel.Core;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Deduplication;
using Wolverine.Runtime;

namespace Wolverine.EntityFrameworkCore.Internals;

// ReSharper disable once InconsistentNaming
/// <summary>
///     Envelope transaction for raw database access for DbContexts w/o the explicit wolverine mappings
/// </summary>
// AOT note (#2746): IDomainEventScraper reflection over runtime DbContext.
// Same chunk Z / chunk P pattern.
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "EFCore envelope transaction reflects over runtime DbContext for domain-event scraping; AOT consumers preserve DbContext / domain-event types via TrimmerRootDescriptor. See AOT guide.")]
[UnconditionalSuppressMessage("Trimming", "IL2075",
    Justification = "EFCore envelope transaction reflects over runtime DbContext for domain-event scraping; AOT consumers preserve DbContext / domain-event types via TrimmerRootDescriptor. See AOT guide.")]
public class EfCoreEnvelopeTransaction : IEnvelopeTransaction, ISagaHistoryTransaction, Wolverine.Actors.IActorReminderTransaction
{
    private readonly MessageContext _messaging;
    private readonly IDomainEventScraper[] _scrapers;
    private readonly IMessageDatabase _database = null!;
    private Action? _onDeduplicationClaimCommitted;

    // Changes each time a pooled DbContext is handed out again
    private readonly DbContextId _contextId;

    public EfCoreEnvelopeTransaction(DbContext dbContext, MessageContext messaging, IEnumerable<IDomainEventScraper> scrapers)
    {
        _messaging = messaging;
        _scrapers = scrapers.ToArray();

        // GH-5731 / GH-5732: the database is the one this DbContext is connected to. A DbContext enrolled in an
        // ancillary store names that store itself; MessageContext.Storage cannot be trusted here, because the
        // generated handler code may build this transaction before it applies the ancillary store to the context.
        // Resolved from Storage, a handler's DbContext on database B carried the MAIN store's database, so the
        // ownership check below thought the inbox row was here, marked it on B's connection (zero rows), and the
        // Handled status it flipped made DurableReceiver skip the mark that would have found it
        //
        // And a DbContext that is NOT enrolled in an ancillary store belongs to the main store, whatever the context
        // says: MessageContext.ReadEnvelope points Storage at the store holding the incoming envelope's row, which for
        // a message published from an ancillary store's transaction is that ancillary store, not this DbContext's
        var stores = messaging.Runtime.Stores;
        var storage = stores != null && stores.HasAncillaryStoreFor(dbContext.GetType())
            ? stores.FindAncillaryStore(dbContext.GetType())
            : messaging.Runtime.Storage;

        if (!messaging.TryFindMessageDatabase(storage, out _database!))
        {
            throw new InvalidOperationException(
                "This Wolverine application is not using Database backed message persistence. Please configure the message persistence");
        }

        DbContext = dbContext;
        _contextId = dbContext.ContextId;
    }

    // Keep this for backward compatibility w/ existing generated code
    public EfCoreEnvelopeTransaction(DbContext dbContext, MessageContext messaging) : this(dbContext, messaging, [])
    {

    }

    public DbContext DbContext { get; }

    // GH-5038: owned by any node (0) under ServerlessWithOutbox, otherwise this node, as every other store
    // writes it, rather than whatever the envelope happened to be stamped with
    private int outgoingOwnerId => _messaging.Runtime.Options.Durability.OutgoingOwnerId;

    public async Task PersistOutgoingAsync(Envelope envelope)
    {
        stampTheStoreHoldingTheRow(envelope);

        if (DbContext.IsWolverineEnabled())
        {
            DbContext.Add(new OutgoingMessage(envelope) { OwnerId = outgoingOwnerId });
        }
        else
        {
            if (DbContext.Database.CurrentTransaction == null)
            {
                await DbContext.Database.BeginTransactionAsync();
            }
            var conn = DbContext.Database.GetDbConnection();
            var tx = DbContext.Database.CurrentTransaction!.GetDbTransaction();
            var cmd = DatabasePersistence.BuildOutgoingStorageCommand(envelope, outgoingOwnerId, _database);
            cmd.Transaction = tx;
            cmd.Connection = conn;

            await cmd.ExecuteNonQueryAsync();
        }
    }

    public async Task PersistOutgoingAsync(Envelope[] envelopes)
    {
        if (envelopes.Length == 0)
        {
            return;
        }

        foreach (var envelope in envelopes) stampTheStoreHoldingTheRow(envelope);

        if (DbContext.IsWolverineEnabled())
        {
            DbContext.AddRange(envelopes.Select(e => new OutgoingMessage(e) { OwnerId = outgoingOwnerId }));
        }
        else
        {
            if (DbContext.Database.CurrentTransaction == null)
            {
                await DbContext.Database.BeginTransactionAsync();
            }
            var conn = DbContext.Database.GetDbConnection();
            var tx = DbContext.Database.CurrentTransaction!.GetDbTransaction();
            var cmd = DatabasePersistence.BuildOutgoingStorageCommand(envelopes, outgoingOwnerId, _database);
            cmd.Transaction = tx;
            cmd.Connection = conn;

            await cmd.ExecuteNonQueryAsync();
        }
    }

    /// <summary>
    ///     GH-5731. Every row this transaction writes goes into this DbContext's database, so that is where the
    ///     envelope has to say it lives: the receiver marks an inbox row handled, and the sending agent deletes an
    ///     outbox row, in <see cref="Envelope.Store" />. The publishing context stamped its own store, which is not
    ///     this one when the DbContext is enrolled in an ancillary store the context was never pointed at, when the
    ///     context was pointed at the store of the message it is handling, or for another tenant database.
    /// </summary>
    private void stampTheStoreHoldingTheRow(Envelope envelope)
    {
        if (!envelope.InboxRowIsIn(_database, _messaging.Runtime.Storage))
        {
            envelope.Store = _database;
        }
    }

    public async Task PersistIncomingAsync(Envelope envelope)
    {
        stampTheStoreHoldingTheRow(envelope);

        if (DbContext.IsWolverineEnabled())
        {
            // For a Wolverine-mapped DbContext the envelope is just tracked and flushed by
            // SaveChangesAsync, so don't force an explicit transaction here. We defer to whatever
            // the ambient transaction mode established: in Eager middleware mode a transaction was
            // already begun (EnrollDbContextInTransaction / StartDatabaseTransactionForDbContext) and
            // the tracked entity enrolls into it at SaveChanges; in Lightweight/lazy mode there is no
            // transaction and SaveChanges provides its own implicit one. This mirrors
            // PersistOutgoingAsync and keeps ScheduleAsync from starting a transaction the caller
            // never asked for (see #3121).
            DbContext.Add(new IncomingMessage(envelope));
        }
        else
        {
            // The raw branch issues an ADO command that has to share the caller's transaction, so
            // here we do need an explicit one when none is already in flight.
            if (DbContext.Database.CurrentTransaction == null)
            {
                await DbContext.Database.BeginTransactionAsync();
            }

            var conn = DbContext.Database.GetDbConnection();
            var tx = DbContext.Database.CurrentTransaction!.GetDbTransaction();
            var builder = _database.ToCommandBuilder();
            DatabasePersistence.BuildIncomingStorageCommand(_database, builder, envelope);


            await using var command = builder.Compile();
            command.Connection = conn;
            command.Transaction = tx;
            await command.ExecuteNonQueryAsync();
        }
    }

    public ValueTask RollbackAsync()
    {
        var current = DbContext.Database.CurrentTransaction;
        if (current == null) return ValueTask.CompletedTask;

        // MessageContext.ClearAllAsync rolls back once more after a failed handler, when the handler has already let
        // go of its DbContext. One from a DbContext pool may be serving another message by then, and this would roll
        // back that message's transaction. Compared after reading the transaction: a context handed out again has its
        // new id before anyone can begin a transaction on it
        if (DbContext.ContextId != _contextId) return ValueTask.CompletedTask;

        return safeRollbackAsync(current);
    }

    // GH-6910. The same guard GH-4239 put on the multi-tenanted path (EfCoreTransactionRollback.SafeRollbackAsync). This
    // is called from the generated catch block, ahead of its `throw;`. After a failed COMMIT the server has already ended
    // the transaction -- a deferred constraint, a serialization failure under Serializable -- and the rollback throws
    // "This NpgsqlTransaction has completed", which replaced the exception that explains the failure, so neither the
    // caller nor an error policy ever saw it. A rollback that fails says nothing the caller can act on
    private static async ValueTask safeRollbackAsync(IDbContextTransaction current)
    {
        try
        {
            await current.RollbackAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Deliberately silent: the original exception propagates from the caller's `throw;`
        }
    }

    // GH-5665: the saga's history row joins the DbContext's open transaction, when there is one. Without one, nothing
    // here would commit a transaction this class began, so the row is written on its own instead

    public async Task<bool> TryPersistSagaHistoryAsync(SagaHistoryRecord record, CancellationToken token)
    {
        if (_database is not ISagaHistoryDatabase history || DbContext.Database.CurrentTransaction == null) return false;

        await history.WriteSagaHistoryAsync(DbContext.Database.CurrentTransaction.GetDbTransaction(), record, token);
        return true;
    }

    public async Task<bool> TryDeleteSagaHistoryAsync(string sagaType, string sagaId, string? tenantId,
        CancellationToken token)
    {
        if (_database is not ISagaHistoryDatabase history || DbContext.Database.CurrentTransaction == null) return false;

        await history.DeleteSagaHistoryAsync(DbContext.Database.CurrentTransaction.GetDbTransaction(), sagaType, sagaId,
            tenantId, token);
        return true;
    }

    // GH-6355: an actor's reminder changes join the DbContext's open transaction, the one that saves the actor, when
    // this DbContext's database is the main message store's, which is where the reminder table is. A tenant database or
    // an ancillary store has no reminder table (its actor store is the null one), and without an open transaction
    // nothing here would commit what was written, so the changes are written right after the commit instead
    public async Task<bool> TryApplyActorReminderChangesAsync(IReadOnlyList<Wolverine.Actors.ActorReminderChange> changes,
        CancellationToken token)
    {
        if (!_database.Actors.Enabled || DbContext.Database.CurrentTransaction == null) return false;

        var tx = DbContext.Database.CurrentTransaction.GetDbTransaction();
        return await new DatabaseEnvelopeTransaction(_database, tx).TryApplyActorReminderChangesAsync(changes, token);
    }

    public async Task<bool> TryMakeEagerIdempotencyCheckAsync(Envelope envelope, DurabilitySettings settings,
        CancellationToken cancellation)
    {
        if (envelope.WasPersistedInInbox) return true;

        // GH-4630: only the raw ADO branch of PersistIncomingAsync needs a transaction of its own -- a
        // Wolverine-mapped DbContext just tracks an entity. Forcing an explicit one unconditionally made this check
        // impossible in Lightweight mode, where nothing downstream would ever commit it and the whole point of the
        // mode is to stay compatible with EnableRetryOnFailure. In Eager mode a transaction is always already open
        // by the time this runs, so this is a no-op there.
        if (DbContext.Database.CurrentTransaction == null && !DbContext.IsWolverineEnabled())
        {
            await DbContext.Database.BeginTransactionAsync(cancellation);
        }

        var copy = Envelope.ForPersistedHandled(envelope, settings.Clock.GetUtcNow(), settings);

        // R2: Lightweight mode on a Wolverine-mapped DbContext has no transaction to write the Handled row into yet.
        // This used to commit it with a SaveChangesAsync of its own, BEFORE the handler ran, so a handler that then
        // failed left a record of completion behind and the redelivery of a message that was never handled was
        // thrown away as a duplicate of itself. Refuse a delivery the inbox already finished now, and leave the row
        // tracked so it commits with the handler's own SaveChangesAsync, or not at all
        if (DbContext.Database.CurrentTransaction == null)
        {
            // Asked of the copy, which carries the received_at its Handled row is written with (GH-6306)
            if (await _database.Inbox.ExistsAsync(copy, cancellation))
            {
                return false;
            }

            await PersistIncomingAsync(copy);
            return true;
        }

        // With a transaction open the row is written into it right away: still the handler's own transaction, so it
        // commits or rolls back with the work, and a concurrent duplicate meets it at the primary key now rather than
        // after the handler has run. MessageContext owns the envelope's flags, and puts them back if this rolls back
        try
        {
            await PersistIncomingAsync(copy);

            if (DbContext.IsWolverineEnabled())
            {
                await DbContext.SaveChangesAsync(cancellation);
            }

            return true;
        }
        // GH-6306: only the provider's unique key violation means the inbox already holds this message. Any other
        // failure -- a NOT NULL column, a lost connection, a timeout -- is not a duplicate, and reporting it as one
        // hid the real error behind a DuplicateIncomingEnvelopeException, so it propagates instead
        catch (Exception e) when (_database.IsUniqueConstraintViolation(e))
        {
            if (DbContext.Database.CurrentTransaction != null)
            {
                await DbContext.Database.CurrentTransaction.RollbackAsync(cancellation);
            }

            return false;
        }
    }

    /// <summary>
    ///     GH-5108. Claim a logical deduplication id on this DbContext's own connection and transaction, so the
    ///     claim commits with the handler's work and rolls back with it -- including when the process dies
    ///     before the commit, which the claim-and-release path cannot survive. Called from generated code
    ///     after the transaction has begun and before the handler runs.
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

        if (DbContext.Database.CurrentTransaction == null)
        {
            await DbContext.Database.BeginTransactionAsync(cancellation);
        }

        var lifetime = window ?? _messaging.Runtime.Options.Durability.DeduplicationWindow;
        var claimed = await store.TryClaimAsync(DbContext.Database.GetDbConnection(),
            DbContext.Database.CurrentTransaction!.GetDbTransaction(), deduplicationId,
            _messaging.Runtime.Options.Durability.Clock.GetUtcNow().Add(lifetime), cancellation);

        if (!claimed)
        {
            // Same message and level as MessageDeduplicator: a duplicate that vanishes silently is
            // indistinguishable from a message that was lost
            _messaging.Runtime.LoggerFactory.CreateLogger<EfCoreEnvelopeTransaction>().LogInformation(
                "Discarding duplicate work for logical deduplication id '{DeduplicationId}'; it was already claimed within the {Window} deduplication window",
                deduplicationId, lifetime);
        }

        return claimed;
    }

    /// <summary>
    ///     GH-5613. Called from generated code once this transaction holds a logical deduplication claim:
    ///     <paramref name="onCommitted" /> runs as soon as the commit carrying the claim succeeds, before the outbox
    ///     flush that can still fail after it.
    /// </summary>
    public void OnDeduplicationClaimCommitted(Action onCommitted) => _onDeduplicationClaimCommitted = onCommitted;

    public ValueTask CommitAsync(CancellationToken cancellation) => CommitAsync(cancellation, true);

    /// <summary>
    ///     GH-4742. The commit, with the outbox flush that normally follows it made optional so a generated
    ///     chain can place a frame strictly BETWEEN the two.
    ///     <para>
    ///     <c>[DeduplicatedWithResponse]</c> has to record the response after the business transaction has
    ///     committed (so a failed commit cannot leave a stored "success" behind) and before the outbox
    ///     flushes (so a flush that throws leaves the work recorded — the envelope rows are durable by then
    ///     and the durability agent will send them — rather than releasing the claim and letting the client's
    ///     retry re-run a handler whose work is already committed). While the commit and the flush were one
    ///     method, and therefore one frame, there was no position in <c>Postprocessors</c> that could express
    ///     that.
    ///     </para>
    ///     <para>
    ///     Passing <c>true</c> is exactly the old behaviour, which is what the parameterless
    ///     <see cref="CommitAsync(CancellationToken)" /> — the <see cref="IEnvelopeTransaction" /> member, and
    ///     what any already-generated code calls — still does. The split chain passes <c>false</c> here and
    ///     emits the flush as its own frame (<c>FlushOutboxAfterCommit</c>).
    ///     </para>
    /// </summary>
    public async ValueTask CommitAsync(CancellationToken cancellation, bool flushOutgoingMessages)
    {
        // Scrape out domain events
        foreach (var scraper in _scrapers)
        {
            await scraper.ScrapeEvents(DbContext, _messaging);
        }
        
        var markedHandled = false;

        // F13: a handler that rescheduled its envelope handed the inbox row back as Scheduled. Neither marking that
        // row Handled nor inserting a Handled one is this execution's to do
        if (_messaging.Envelope != null && _messaging.Envelope.Destination != null && !_messaging.HasRescheduledEnvelope)
        {
            var conn = DbContext.Database.GetDbConnection();
            var tx = DbContext.Database.CurrentTransaction?.GetDbTransaction();
            
            // GH-5423: eager idempotency already wrote this execution's Handled row into the transaction
            if (_messaging.EagerIdempotencyRowWritten)
            {
                markedHandled = true;
            }

            // Are we marking an existing envelope as persisted?
            else if (_messaging.Envelope.WasPersistedInInbox)
            {
                // GH-5040: only when this DbContext's database holds the row. A durable PostgreSQL queue moves
                // the row into the MAIN store's inbox on dequeue, while a DbContext enrolled in an ancillary
                // store points _database at another database. Marking it here updated zero rows, and the
                // Handled status below made DurableReceiver skip the mark that would have found it
                if (_messaging.Envelope.InboxRowIsIn(_database, _messaging.Runtime.Storage))
                {
                    var keepUntil =
                        _messaging.Runtime.Options.Durability.Clock.GetUtcNow().Add(_messaging.Runtime.Options.Durability.KeepAfterMessageHandling);

                    // Route through the store rather than binding the id here: the generic Weasel path binds
                    // a Guid as DbType.Guid, which ODP.NET rejects against Oracle's RAW(16) id columns
                    // (GH-3581). The store knows how to bind for its own provider.
                    await _database.MarkIncomingEnvelopeAsHandledInTransactionAsync(conn, tx, _messaging.Envelope,
                        keepUntil, cancellation);

                    markedHandled = true;
                }
            }

            // Or inserting a record just to tell the inbox about
            // handled messages for the sake of idempotency
            else
            {
                var envelope = Envelope.ForPersistedHandled(_messaging.Envelope, _messaging.Runtime.Options.Durability.Clock.GetUtcNow(), _messaging.Runtime.Options.Durability);
                await PersistIncomingAsync(envelope);

                markedHandled = true;
            }
        }

        // GH-3744/GH-4628: on a Wolverine-mapped DbContext both the scrape above (a durable route runs
        // through PersistOutgoingAsync/PersistIncomingAsync, which only Add() an
        // OutgoingMessage/IncomingMessage to the change tracker) and the handled-row branch just
        // tracked entities -- and both ran AFTER the SaveChangesAsync that the EF Core transactional
        // middleware emits. Committing straight from here therefore committed the aggregate and
        // dropped every envelope those steps produced; the messages were still *sent* in memory, so
        // tracked-session assertions passed while the durability row was silently missing. Flush the
        // tracker so they land inside this transaction. This mirrors what
        // CommitTenantedDbContextTransaction already does on the multi-tenanted path, and is a no-op
        // when nothing was tracked. The raw (non Wolverine-mapped) branches above write through ADO
        // commands on this same transaction, so they need no flush.
        if (DbContext.IsWolverineEnabled())
        {
            await DbContext.SaveChangesAsync(cancellation);
        }

        if (DbContext.Database.CurrentTransaction != null)
        {
            try
            {
                await DbContext.Database.CurrentTransaction.CommitAsync(cancellation);
            }
            catch (Exception e) when (markedHandled)
            {
                // GH-5410: a COMMIT can apply on the server and still fail on the client -- a command timeout or a
                // dropped connection while the reply is on its way. Treated as a failure, the error policy
                // dead-lettered work that had committed (so a replay ran it twice) and the cascades this
                // transaction had already persisted were never handed to their queues. The inbox row this
                // transaction marked Handled says which way the commit went.
                if (!await theCommitAppliedAsync(e, cancellation))
                {
                    throw;
                }
            }

            var onCommitted = _onDeduplicationClaimCommitted;
            _onDeduplicationClaimCommitted = null;
            onCommitted?.Invoke();
        }

        // F25: Handled only once the mark has actually committed, as Marten and Polecat do. DurableReceiver skips
        // its own mark for a Handled envelope, so flipping this before a commit that then failed -- and an error
        // policy that discarded the message -- left the row Incoming, to run again after a restart
        if (markedHandled)
        {
            _messaging.Envelope!.Status = EnvelopeStatus.Handled;
        }

        if (flushOutgoingMessages)
        {
            await EfCoreOutboxFlushing.FlushOutgoingMessagesAsync(_messaging);
        }
    }
    
    private async Task<bool> theCommitAppliedAsync(Exception commitFailure, CancellationToken cancellation)
    {
        var envelope = _messaging.Envelope!;
        var logger = _messaging.Runtime.LoggerFactory.CreateLogger<EfCoreEnvelopeTransaction>();

        // Release the transaction first. If the COMMIT never reached the server it is still open and holding the
        // inbox row, so the probe below would wait on it until the command timed out. If the COMMIT did apply,
        // rolling back fails harmlessly
        try
        {
            await DbContext.Database.RollbackTransactionAsync(CancellationToken.None);
        }
        catch (Exception)
        {
            // Nothing to roll back, or no connection left to do it on
        }

        try
        {
            // On a connection of the store's own: the DbContext's may be the one that just broke
            if (!await _database.Inbox.IsHandledAsync(envelope, CancellationToken.None))
            {
                return false;
            }
        }
        catch (Exception probeFailure)
        {
            logger.LogError(probeFailure,
                "The commit of envelope {EnvelopeId} failed, and checking whether it applied failed too. Treating the commit as failed",
                envelope.Id);
            return false;
        }

        logger.LogWarning(commitFailure,
            "The commit of envelope {EnvelopeId} reported an error, but the inbox shows it applied. Treating the message as handled",
            envelope.Id);

        return true;
    }

    public static bool IsDisposed(DbContext context)
    {
        var result = true;

        var typeDbContext = typeof(DbContext);
        var typeInternalContext = typeDbContext.Assembly.GetType("System.Data.Entity.Internal.InternalContext");

        var internalContextField = typeDbContext.GetField("_internalContext", BindingFlags.NonPublic | BindingFlags.Instance);
        var isDisposedProperty = typeInternalContext!.GetProperty("IsDisposed");

        var ic = internalContextField!.GetValue(context);

        if (ic != null)
        {
            result = (bool)isDisposedProperty!.GetValue(ic)!;
        }

        return result;
    }
}