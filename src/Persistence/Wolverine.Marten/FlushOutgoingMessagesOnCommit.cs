using Marten;
using Marten.Services;
using Wolverine.Marten.Persistence.Operations;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;

namespace Wolverine.Marten;

internal class FlushOutgoingMessagesOnCommit : DocumentSessionListenerBase
{
    private readonly MessageContext _context;
    private readonly PostgresqlMessageStore _messageStore;

    // Tracks whether BeforeSaveChangesAsync queued the "mark incoming handled"
    // UPDATE into this batch. The in-memory Envelope.Status flag is only flipped
    // once the commit actually succeeds (in AfterCommitAsync). Flipping it before
    // the commit left it stale on rollback (e.g. a duplicate document insert), so
    // DurableReceiver's _markAsHandled optimization — which skips the real UPDATE
    // when Status == Handled — would strand the row as 'Incoming' forever and it
    // would be reprocessed on every reclaim/restart. See
    // Bug_discard_after_failed_outbox_commit.
    private bool _queuedHandledUpdate;

    public FlushOutgoingMessagesOnCommit(MessageContext context, PostgresqlMessageStore messageStore)
    {
        _context = context;
        _messageStore = messageStore;
    }

    public override Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token)
    {
        _queuedHandledUpdate = false;

        // No need to do anything for HTTP requests
        if (_context.Envelope == null)
        {
            return Task.CompletedTask;
        }

        // Mark as handled!
        if (_context.Envelope.Destination != null)
        {
            // GH-6051: an earlier save of this execution already committed the mark, and AfterCommitAsync flipped the
            // status. Marking again matches no row, and the handled-elsewhere fence (GH-5423) tells its own row from
            // another execution's by the keep_until a save writes, so a second save with a new keep_until took its
            // own committed mark for another execution's, rolled back and discarded the envelope. A resumed stale
            // node still holds its envelope as Incoming, so the fence still runs for it
            if (_context.Envelope.Status == EnvelopeStatus.Handled) return Task.CompletedTask;

            // F13: a handler that rescheduled its envelope handed the row back as Scheduled; marking it here lost the run
            if (_context.Envelope.WasPersistedInInbox && !_context.HasRescheduledEnvelope)
            {
                // Determine which store's incoming table to update. The envelope may have been
                // persisted in the ancillary store (if on a different database) or the
                // main store (default). We need to update the correct table.
                //
                // GH-4705: the STORE rather than just its table name, so the statement can come from
                // MessageDatabase<T> instead of being hand-written here. Its MarkAsHandledTableName is
                // the same table, spelled the way that store's own mark-as-handled spells it.
                var incomingStore = _messageStore;

                if (_messageStore.Role == MessageStoreRole.Ancillary)
                {
                    if (_context.Envelope.Store is PostgresqlMessageStore envelopeStore)
                    {
                        // Envelope was routed to a specific store. Only fold the
                        // handled-update into THIS Marten transaction if envelopeStore
                        // sits on the same connection / schema as _messageStore — the
                        // session is open against _messageStore's database, so an
                        // UPDATE against a different database's inbox table simply
                        // can't run here. Compare by Uri (the existing same-database
                        // heuristic in the envelope.Store==null branch below uses
                        // the same approach), which keeps this from depending on
                        // IMessageStore.Id and matches the local notion of "same
                        // store" the rest of this method already uses.
                        //
                        // Cross-store envelopes (e.g. a main-store handler dispatches
                        // a local message to an ancillary-store handler — GH-2669)
                        // are skipped here so the envelope's owning store handles
                        // the mark-handled separately via its own connection.
                        if (envelopeStore.Uri == _messageStore.Uri)
                        {
                            incomingStore = envelopeStore;
                        }
                        else
                        {
                            return Task.CompletedTask;
                        }
                    }
                    else if (_context.Envelope.Store == null)
                    {
                        // GH-2382: Envelope was persisted in the main store. If we're on the
                        // same database, we can still update it within this transaction.
                        if (_context.Runtime.Storage is PostgresqlMessageStore mainStore
                            && mainStore.Uri == _messageStore.Uri)
                        {
                            incomingStore = mainStore;
                        }
                        else
                        {
                            // Different database — can't update cross-database in one transaction.
                            // Let DurableReceiver handle it via the main store.
                            return Task.CompletedTask;
                        }
                    }
                }

                var keepUntil = DateTimeOffset.UtcNow.Add(_context.Runtime.Options.Durability.KeepAfterMessageHandling);

                // GH-4705: this used to be a hand-written "... where id = ?", which retired EVERY
                // destination's copy of a fanned-out message under IdAndDestination -- including copies whose
                // own handler had not run, which are then never recovered because the durability agent only
                // picks up Incoming rows -- and skipped the partition-aware shape on the one provider that
                // has inbox partitioning. QueueSqlCommand binds positionally, so the store hands back the
                // arguments in placeholder order rather than this method trying to mirror it.
                //
                // GH-4736: and ONE STATEMENT AT A TIME. QueueSqlCommand rejects any SQL containing a ';',
                // so the partition-aware shape -- a DELETE followed by an UPDATE -- could never pass through
                // it as a single string: under EnableInboxPartitioning every durable-inbox message whose
                // handler committed through a Marten session was dead-lettered. Marten runs queued commands
                // in the order they were queued, which is the order the DELETE and the UPDATE need.
                var markHandled = incomingStore.BuildMarkIncomingAsHandled(_context.Envelope, keepUntil, "?", "?", "?");
                foreach (var statement in markHandled.Statements)
                {
                    session.QueueSqlCommand(statement.Sql, statement.Arguments);
                }

                // GH-5423: and refuse to commit work another execution has already finished. Not for eager
                // idempotency, which wrote this execution's own Handled row earlier in the same session
                if (!_context.EagerIdempotencyRowWritten)
                {
                    var check = incomingStore.BuildHandledElsewhereCheck(_context.Envelope,
                        MarkAsHandledCommand.KeepUntilForMark(keepUntil), "?", "?", "?");
                    session.QueueOperation(new AssertNotHandledElsewhere(check, _context.Envelope));
                }

                // Defer the in-memory status flip to AfterCommitAsync — the UPDATE
                // above is only durable if this batch commits. See _queuedHandledUpdate.
                _queuedHandledUpdate = true;
            }

            // This was buggy in real usage.
            // else
            // {
            //     var envelope = Envelope.ForPersistedHandled(_context.Envelope, DateTimeOffset.UtcNow, _context.Runtime.Options.Durability);
            //     session.QueueOperation(new StoreIncomingEnvelope(_messageStore.IncomingFullName, envelope));
            // }


        }

        return Task.CompletedTask;
    }

    public override Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
    {
        // The queued mark-handled UPDATE is only durable now that the commit
        // succeeded, so it's safe to trust the in-memory optimization flag.
        if (_queuedHandledUpdate && _context.Envelope != null)
        {
            _context.Envelope.Status = EnvelopeStatus.Handled;
        }

        // GH-5016: nothing can be trusted to run after a serverless request completes, so the messages are
        // sent right now and their outbox rows deleted in one batch. A failed send stays in the outbox
        // for the next durability pass
        if (_context.Runtime.Options.Durability.Mode == DurabilityMode.ServerlessWithOutbox)
        {
            return _context.SendAllOutgoingMessagesInlineAsync();
        }

        return _context.FlushOutgoingMessagesAsync();
    }
}