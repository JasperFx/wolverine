using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Raven.Client;
using Raven.Client.Documents.Commands.Batches;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Queries;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;
using Raven.Client.Exceptions.Documents.Session;
using Sparrow.Json;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.RavenDb.Internals;

public partial class RavenDbMessageStore : IMessageInbox, IDeadLetterFaultStorage
{
    public async Task ScheduleExecutionAsync(Envelope envelope)
    {
        // GH-4216: a Handled document is never resurrected by a late retry booking. It is the dedup window's
        // record that the message completed; flipping it back to Scheduled with its body intact ran the
        // message a second time. The check lives in the patch script rather than the query on purpose: a
        // query on id() alone needs no index, while "and m.Status != $handled" made this an index query that
        // CI's RavenDB refused with "Cannot perform bulk operation. Index is stale."
        var query = """
            from IncomingMessages as m
            where id() = $id
            update {
                if (this.Status !== $handled) {
                    this.ExecutionTime = $time;
                    this.Status = $status;
                    this.Attempts = $attempts;
                    this.OwnerId = 0;
                    this.LastOwnershipAt = null;
                    this.Body = $body;
                }
            }
            """;

        var operation = new PatchByQueryOperation(new IndexQuery
        {
            Query = query,
            WaitForNonStaleResults = true,
            QueryParameters = new Parameters()
            {
                {"id", _identity(envelope)},
                {"attempts", envelope.Attempts},
                {"status", EnvelopeStatus.Scheduled},
                {"handled", EnvelopeStatus.Handled},
                {"time", envelope.ScheduledTime},

                // GH-5312: the body is the serialized envelope, headers included. A retry changes the headers --
                // the failed attempt's activity id (GH-4398) rides in one -- so it is rewritten with the rest
                {"body", EnvelopeSerializer.Serialize(envelope)}
            }
        });

        var op = await _store.Operations.SendAsync(operation);
        await op.WaitForCompletionAsync();
    }

    public async Task DeleteIncomingEnvelopeAsync(Envelope envelope)
    {
        using var session = _store.OpenAsyncSession();
        session.Delete(_identity(envelope));
        await session.SaveChangesAsync();
    }

    public async Task MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception)
    {
        using var session = _store.OpenAsyncSession();
        await stageDeadLetterMoveAsync(session, envelope, exception);
        await session.SaveChangesAsync();
    }

    /// <summary>
    /// GH-5554. The dead-letter move and the dead letter's durable faults in one session, which RavenDB saves as one
    /// batch
    /// </summary>
    async Task IDeadLetterFaultStorage.MoveToDeadLetterStorageAsync(Envelope envelope, Exception? exception,
        DeadLetterFaults faults)
    {
        using var session = _store.OpenAsyncSession();
        await stageDeadLetterMoveAsync(session, envelope, exception);

        foreach (var outgoing in faults.Outgoing)
        {
            await session.StoreAsync(new OutgoingMessage(outgoing) { OwnerId = _options.Durability.OutgoingOwnerId });
        }

        foreach (var incoming in faults.Incoming)
        {
            await StoreIncomingAsync(session, incoming);
        }

        faults.AssertCanCommit();
        await session.SaveChangesAsync();

        foreach (var outgoing in faults.Outgoing) outgoing.WasPersistedInOutbox = true;
        faults.Written = true;
    }

    private async Task stageDeadLetterMoveAsync(IAsyncDocumentSession session, Envelope envelope, Exception? exception)
    {
        session.Delete(_identity(envelope));
        var dlq = new DeadLetterMessage(envelope, exception, _options.Durability.DeadLetterFingerprinter, _options.Durability.Clock)
        {
            // GH-6153. Includes the destination under MessageIdentity.IdAndDestination
            Id = DeadLetterIdFor(envelope)
        };

        if (envelope.DeliverBy.HasValue)
        {
            dlq.ExpirationTime = envelope.DeliverBy.Value;
        }
        else
        {
            dlq.ExpirationTime = _options.Durability.Clock.GetUtcNow().Add(_options.Durability.DeadLetterQueueExpiration);
        }

        await session.StoreAsync(dlq);
    }

    public async Task IncrementIncomingEnvelopeAttemptsAsync(Envelope envelope)
    {
        using var session = _store.OpenAsyncSession();
        session.Advanced.Patch<IncomingMessage, int>(_identity(envelope), x => x.Attempts, envelope.Attempts);
        await session.SaveChangesAsync();
    }

    public async Task StoreIncomingAsync(Envelope envelope)
    {
        using var session = _store.OpenAsyncSession();
        session.Advanced.UseOptimisticConcurrency = true;

        try
        {
            await StoreIncomingAsync(session, envelope);
            await session.SaveChangesAsync();
        }
        catch (ConcurrencyException)
        {
            throw new DuplicateIncomingEnvelopeException(envelope);
        }
    }

    public async Task StoreIncomingAsync(IReadOnlyList<Envelope> envelopes)
    {
        using var session = _store.OpenAsyncSession();
        session.Advanced.UseOptimisticConcurrency = true;

        try
        {
            foreach (var envelope in envelopes)
            {
                await StoreIncomingAsync(session, envelope);
            }

            await session.SaveChangesAsync();
        }
        catch (NonUniqueObjectException)
        {
            // Same envelope identity appeared twice in this batch (e.g. broker
            // redelivery race). Identify which envelopes already exist so
            // DurableReceiver only completes the actual duplicates and
            // re-pipelines the fresh ones.
            throw new DuplicateIncomingEnvelopeException(await findDuplicatesAsync(envelopes));
        }
        catch (ConcurrencyException)
        {
            // At least one envelope is already in the inbox; same fallback contract.
            throw new DuplicateIncomingEnvelopeException(await findDuplicatesAsync(envelopes));
        }
    }

    /// <summary>
    /// GH-5036. A document stored already Handled, as the deduplication of a push receiver under
    /// <see cref="DurabilityMode.ServerlessWithOutbox"/> does for every message, carries the same
    /// <c>@expires</c> that <see cref="MarkIncomingEnvelopeAsHandledAsync(Envelope)"/> stamps, so RavenDb's
    /// expiration feature removes it when that is turned on. A durability pass deletes it by
    /// <see cref="IncomingMessage.KeepUntil"/> either way
    /// </summary>
    internal async Task<IncomingMessage> StoreIncomingAsync(IAsyncDocumentSession session, Envelope envelope, bool mustNotExist = false)
    {
        var incoming = new IncomingMessage(envelope, this);

        // An owned Incoming document's clock starts on the server's clock when this session saves it. A handler can
        // stage a child long before it saves
        if (incoming.LastOwnershipAt.HasValue) StartOwnershipClockOnSave(session);

        if (mustNotExist)
        {
            // GH-6316. An empty change vector is RavenDB's "this document must not exist yet"
            await session.StoreAsync(incoming, string.Empty, incoming.Id);
        }
        else
        {
            await session.StoreAsync(incoming);
        }

        if (incoming.KeepUntil.HasValue)
        {
            session.Advanced.GetMetadataFor(incoming)[Constants.Documents.Metadata.Expires] =
                incoming.KeepUntil.Value.UtcDateTime;
        }

        return incoming;
    }

    private async Task<IReadOnlyList<Envelope>> findDuplicatesAsync(IReadOnlyList<Envelope> envelopes)
    {
        var duplicates = new List<Envelope>();
        foreach (var envelope in envelopes)
        {
            if (await ExistsAsync(envelope, CancellationToken.None).ConfigureAwait(false))
            {
                duplicates.Add(envelope);
            }
        }

        // Backend reported a duplicate but no envelope id matches an existing
        // row (e.g. intra-batch collision with no prior insert). Surface every
        // envelope so the per-envelope retry path can sort it out.
        return duplicates.Count > 0 ? duplicates : envelopes;
    }

    public async Task<bool> ExistsAsync(Envelope envelope, CancellationToken cancellation)
    {
        using var session = _store.OpenAsyncSession();
        var identity = IdentityFor(envelope);
        return (await session.LoadAsync<IncomingMessage>(identity, cancellation)) != null;
    }

    // GH-5049. Same identity as ExistsAsync, but only a document the inbox has finished with counts
    public async Task<bool> IsHandledAsync(Envelope envelope, CancellationToken cancellation)
    {
        using var session = _store.OpenAsyncSession();
        var identity = IdentityFor(envelope);
        var message = await session.LoadAsync<IncomingMessage>(identity, cancellation);
        return message?.Status == EnvelopeStatus.Handled;
    }

    public async Task RescheduleExistingEnvelopeForRetryAsync(Envelope envelope)
    {
        envelope.Status = EnvelopeStatus.Scheduled;
        envelope.OwnerId = TransportConstants.AnyNode;

        // GH-4216. This was INSERT-only, so it threw DuplicateIncomingEnvelopeException whenever a document already
        // existed for the identity -- which is the normal case this method exists for (GH-2462 / GH-2823 on the
        // relational stores). Update first, insert only when nothing is there, and leave a Handled document
        // alone: the message already completed, so a retry booked after the fact is discarded
        using var session = _store.OpenAsyncSession();
        var existing = await session.LoadAsync<IncomingMessage>(_identity(envelope));

        if (existing == null)
        {
            await StoreIncomingAsync(envelope);
            return;
        }

        if (existing.Status == EnvelopeStatus.Handled)
        {
            return;
        }

        await ScheduleExecutionAsync(envelope);
    }

    internal TimeProvider AcknowledgementRetryClock { get; init; } = TimeProvider.System;

    private static readonly TimeSpan[] _acknowledgementDelays =
    [
        TimeSpan.Zero, TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5)
    ];

    public Task MarkIncomingEnvelopeAsHandledAsync(Envelope envelope) => MarkIncomingEnvelopeAsHandledAsync([envelope]);

    public async Task MarkIncomingEnvelopeAsHandledAsync(IReadOnlyList<Envelope> envelopes)
    {
        if (envelopes.Count == 0) return;

        var pending = envelopes.Select(_identity).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var token = _options.Durability.Cancellation;
        foreach (var delay in _acknowledgementDelays)
        {
            if (delay != TimeSpan.Zero) { await Task.Delay(delay, AcknowledgementRetryClock, token); }

            await acknowledgePendingAsync(pending, token);
            if (pending.Count == 0) return;
        }

        // A repeat after retention cleanup also finds no document. Throwing here would put
        // that completion back into the receiver's retry loop indefinitely.
        _logger.LogWarning("RavenDB could not confirm inbox acknowledgement after {Attempts} attempts for {InboxIds}",
            _acknowledgementDelays.Length, string.Join(", ", pending));
    }

    // Track acknowledgements per message so we can retry any message that replication
    // has yet to deliver to this RavenDB node.
    private async Task acknowledgePendingAsync(HashSet<string> pending, CancellationToken token)
    {
        var patch = buildMarkAsHandledPatch();

        var commands = pending.Select(id => new PatchCommandData(id, null, patch)).ToArray();
        var executor = _store.GetRequestExecutor();
        using var context = executor.ContextPool.AllocateOperationContext(out var json);
        using var batch = new SingleNodeBatchCommand(_store.Conventions, commands);
        await executor.ExecuteAsync(batch, json, token: token);

        foreach (var result in batch.Result.Results.OfType<BlittableJsonReaderObject>())
        {
            if (result.TryGet("Id", out string id) && result.TryGet("PatchStatus", out PatchStatus status)
                && status is PatchStatus.Patched or PatchStatus.NotModified)
            {
                pending.Remove(id);
            }
        }
    }

    /// <summary>
    /// GH-6824. The same mark as <see cref="MarkIncomingEnvelopeAsHandledAsync(Envelope)"/>, as a command for the
    /// handler's own session to save with its work, so the envelope is Handled exactly when that work is committed
    /// </summary>
    internal ICommandData BuildMarkAsHandledCommand(Envelope envelope)
    {
        return new PatchCommandData(_identity(envelope), null, buildMarkAsHandledPatch(fenced: true));
    }

    // A document that is already Handled is left alone, so its KeepUntil still tells one execution's mark from another's.
    // GH-6829: fenced, the mark that rides a handler's own save refuses instead, which fails the whole batch and rolls the
    // handler's work back: another execution already finished this message. The handler's own Eager Handled document
    // never meets the fence, because that execution queues no mark (RavenDbEnvelopeTransaction.QueueInboxMark)
    private PatchRequest buildMarkAsHandledPatch(bool fenced = false)
    {
        var handledAlready = fenced
            ? $"if (this.Status === args.handled) throw '{RavenDbInboxMarking.HandledElsewhereMarker}';"
            : "if (this.Status === args.handled) return;";

        return new PatchRequest
        {
            Script = """
                if (this["@metadata"]["@collection"] !== args.collection) return;
                """ + handledAlready + """

                this.Status = args.handled;
                this.OwnerId = args.owner;
                this.LastOwnershipAt = null;
                this.KeepUntil = args.expires;
                this["@metadata"]["@expires"] = args.expires;
                """,
            Values =
            {
                ["collection"] = _store.Conventions.GetCollectionName(typeof(IncomingMessage)),
                ["handled"] = _store.Conventions.SaveEnumsAsIntegers ? (int)EnvelopeStatus.Handled : nameof(EnvelopeStatus.Handled),
                ["owner"] = TransportConstants.AnyNode,
                ["expires"] = _options.Durability.Clock.GetUtcNow().Add(KeepAfterMessageHandling)
            }
        };
    }

    public async Task ReleaseIncomingAsync(int ownerId, Uri receivedAt)
    {
        using var session = _store.OpenAsyncSession();
        var command = """
            from IncomingMessages as m
            where m.OwnerId = $owner and m.ReceivedAt = $uri
            update
            {
                m.OwnerId = 0;
                m.LastOwnershipAt = null;
            }
            """;

        var query = new IndexQuery
        {
            Query = command,
            WaitForNonStaleResults = true,
            WaitForNonStaleResultsTimeout = 5.Seconds(),
            QueryParameters = new Parameters()
            {
                {"owner", ownerId},
                // GH-4216: the document's property is ReceivedAt (there is no Destination), stored as the Uri's string
                {"uri", receivedAt.ToString()}
            }
        };

        var op = await _store.Operations.SendAsync(new PatchByQueryOperation(query));
        await op.WaitForCompletionAsync();
    }
}