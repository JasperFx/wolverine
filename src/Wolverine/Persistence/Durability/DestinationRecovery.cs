using Wolverine.Configuration;
using Microsoft.Extensions.Logging;
using Wolverine.Logging;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Persistence.Durability;

/// <summary>
/// GH-5587. Durable recovery for one destination: what each message store's durability agent runs on that
/// destination's <see cref="RecoveryLanes">lane</see>, so that it never waits on any other destination.
/// </summary>
internal static class DestinationRecovery
{
    /// <summary>
    /// The lanes of a running Wolverine application, or null for a runtime that has none (test doubles), in which case
    /// recovery runs in place as it always did
    /// </summary>
    public static RecoveryLanes? LanesFor(IWolverineRuntime runtime)
    {
        return (runtime as WolverineRuntime)?.RecoveryLanes;
    }

    /// <summary>
    /// GH-6014. The sending agent that recovered outgoing envelopes for <paramref name="destination"/> go through. A row
    /// in the outbox is durable by definition, so when the recovery is the first thing to build the destination's
    /// endpoint (a conventionally routed exchange this node has not published to yet, say), that endpoint is built
    /// durable wherever its transport supports it. Without a subscription at compile time the durable outbox policy
    /// would skip it, leave it inline for the rest of the process, and the recovered row would never be deleted. An
    /// endpoint the application already configured is left as it is
    /// </summary>
    public static ISendingAgent SendingAgentForRecovery(IWolverineRuntime runtime, Uri destination)
    {
        var transport = runtime.Options.Transports.ForScheme(destination.Scheme);
        // Not TryGetEndpoint(): the broker transports create the endpoint on a miss
        var isNew = transport != null && !transport.Endpoints().Any(x => x.Uri == destination);

        return runtime.Endpoints.GetOrBuildSendingAgent(destination, isNew ? makeDurable : null);
    }

    private static void makeDurable(Endpoint endpoint)
    {
        if (endpoint.SupportsMode(EndpointMode.Durable))
        {
            endpoint.Mode = EndpointMode.Durable;
        }
    }

    /// <summary>
    /// Recover up to <paramref name="maxCount" /> incoming envelopes for one destination (as many as there are when it is
    /// null), a page at a time and only while its listener has room for the next page. Each page is claimed before it is handed to the listener, one
    /// envelope at a time, and whatever the listener did not take is released for any node to recover.
    /// </summary>
    /// <remarks>
    /// GH-6779. This is a <see cref="RecoveryDrain" />: once the listener is full it waits, for up to
    /// <see cref="DurabilitySettings.ScheduledJobPollingTime" /> in all, for the listener to work its queue down to its
    /// <see cref="BufferingLimits.Restart" /> and then goes on, instead of stopping and leaving the rest for the next
    /// recovery poll. With handlers slower than the claim loop that held recovery near one buffer's worth per poll. A
    /// pass takes at most <paramref name="maxPages"/> pages.
    /// </remarks>
    /// <param name="maxCount">
    /// How many envelopes the recovery poll counted for this destination, which bounds the pass. Null for a store whose
    /// poll does not count them (RavenDB, CosmosDB): the pass then goes on until a page comes back short, or another
    /// stop condition of the drain
    /// </param>
    /// <param name="maxPages">
    /// The most pages the pass takes, or null for no page limit: <see cref="DurabilitySettings.InboxRecoveryMaxPagesPerPass"/>
    /// for the relational stores, <see cref="DurabilitySettings.DocumentStoreInboxRecoveryMaxPagesPerPass"/> for RavenDB
    /// and CosmosDB
    /// </param>
    /// <param name="pageSizeFor">The size of the next page, given how many envelopes are left to recover</param>
    /// <param name="runtime">
    /// GH-6805. The runtime whose receivers are asked which recovered envelopes are still in flight on this node, so
    /// they are claimed but not queued a second time. Null skips that check
    /// </param>
    public static async Task<RecoveryDrainResult> RecoverIncomingAsync(IMessageStore store, Uri destination,
        IListenerCircuit circuit, int? maxCount, int? maxPages, Func<int, int> pageSizeFor, DurabilitySettings settings,
        ILogger logger, RecoveryLanes? lanes, CancellationToken token, IWolverineRuntime? runtime = null)
    {
        var remaining = maxCount;

        // With no count, as many as one page may hold are left as far as the page size is concerned
        int left() => remaining ?? settings.RecoveryBatchSize;

        // GH-6860. Room for a FULL page (or for all that is left), not for any page at all. With a fast page read, room
        // for "any page" let the drain top up a nearly full listener in slivers of a dozen rows, a claim per sliver,
        // instead of waiting for the listener to come down to its restart limit and handing it a run of full pages.
        // Never more than the listener can have room for once it is down to that limit, or a small buffer never fits one
        int fullPage()
        {
            var limits = circuit.Endpoint.BufferingLimits;
            return Math.Max(1, Math.Min(Math.Min(settings.RecoveryBatchSize, left()), limits.Maximum - limits.Restart - 1));
        }

        // GH-3590 defense in depth: a single node listener's inbox is recovered by the node hosting it
        var room = new ListenerRecoveryRoom(circuit,
            () => left() <= 0 || pageSizeFor(left()) >= fullPage(),
            () => circuit.Endpoint.IsSingleNodeListener);

        var result = await RecoveryDrain.RunAsync(async t =>
            {
                // The count the poll saw is all recovered
                if (left() <= 0) return new RecoveryPage(0, 0);

                // Checked before anything is claimed: a listener with no room gets nothing. The drain only asks for a
                // page when there was room a moment ago, so this is a listener that filled up in between
                var pageSize = pageSizeFor(left());
                if (pageSize <= 0) return RecoveryPage.Halt(0, 0);

                var (loaded, claimed, inFlight) = lanes == null
                    ? await claimIncomingAsync(store, destination, pageSize, settings, runtime).ConfigureAwait(false)
                    : await lanes.ClaimAsync(() => claimIncomingAsync(store, destination, pageSize, settings, runtime), t)
                        .ConfigureAwait(false);

                if (loaded == 0) return new RecoveryPage(pageSize, 0);

                // Another recovery pass claimed these candidates first. It owns the enqueue now
                if (claimed.Count == 0) return RecoveryPage.Halt(pageSize, loaded);

                // GH-6805. This node was taken for dead while it kept working, and the orphan sweep handed back rows it is
                // still running. They stay claimed by this node, as they were before the sweep, and the copy already in
                // memory finishes them. Queueing them again would run each one twice here
                var toEnqueue = InFlightEnvelopes.Without(claimed, inFlight, out var skipped);
                if (skipped > 0)
                {
                    logger.LogDebug(
                        "Skipped {Count} recovered messages for listener {Listener} that are still in flight on this node",
                        skipped, destination);
                }

                if (!await admitAsync(store, destination, circuit, toEnqueue, logger, t).ConfigureAwait(false))
                {
                    return RecoveryPage.Halt(pageSize, loaded);
                }

                if (toEnqueue.Count > 0)
                {
                    logger.RecoveredIncoming(toEnqueue);
                    logger.LogInformation("Successfully recovered {Count} messages from the inbox for listener {Listener}",
                        toEnqueue.Count, destination);
                }

                // By the page size, as before: the count the poll saw bounds the pass, and a row lost to another node
                // is that node's to deliver
                if (remaining.HasValue) remaining -= pageSize;

                return new RecoveryPage(pageSize, loaded);
            }, maxPages, settings.ScheduledJobPollingTime, room.Check, token)
            .ConfigureAwait(false);

        if (result.StoppedBy is RecoveryDrainStop.NoRoom or RecoveryDrainStop.Closed ||
            (result.StoppedBy == RecoveryDrainStop.Halted && result.Taken == 0))
        {
            logger.LogInformation(
                "Unable to recover inbox messages to destination {Destination}. Listener has status {Status}, queued count {QueuedCount}, and BufferingLimits {BufferedLimits}",
                destination, circuit.Status, circuit.QueueCount, circuit.Endpoint.BufferingLimits);
        }

        logger.LogDebug(
            "Inbox recovery for {Destination} took {Pages} page(s) and {Count} messages and stopped on {Reason}",
            destination, result.Pages, result.Taken, result.StoppedBy);

        return result;
    }

    private static async Task<(int Loaded, IReadOnlyList<Envelope> Claimed, HashSet<Guid>? InFlight)> claimIncomingAsync(
        IMessageStore store, Uri destination, int pageSize, DurabilitySettings settings, IWolverineRuntime? runtime)
    {
        var candidates = await store.LoadPageOfGloballyOwnedIncomingAsync(destination, pageSize).ConfigureAwait(false);

        // Ensure each recovered envelope carries a reference to the store it was loaded from.
        // This is critical for ancillary stores: without this, the envelope's Store property
        // is null and DelegatingMessageInbox falls back to the main store when marking the
        // envelope as handled — leaving it stuck as "Incoming" in the ancillary store.
        // See https://github.com/JasperFx/wolverine/issues/2318
        foreach (var envelope in candidates)
        {
            envelope.Store ??= store;
        }

        if (candidates.Count == 0) return (0, [], null);

        // GH-6805. Read BEFORE the claim. The claim only takes rows still Incoming, and an execution here marks its row
        // handled before it stops counting as in flight, so a message that finishes between this read and the claim is
        // not claimed at all. Read after the claim instead, it could be claimed, then finish, then be missed and queued
        // a second time
        var inFlight = InFlightEnvelopes.Find(runtime, destination, candidates);

        var claimed = await store.TryClaimIncomingAsync(settings.AssignedNodeNumber, candidates).ConfigureAwait(false);
        return (candidates.Count, claimed, inFlight);
    }

    // One envelope at a time, so that a failure or a stop part way through releases only what the listener never took.
    // Releasing an envelope it had already taken would run it twice
    private static async Task<bool> admitAsync(IMessageStore store, Uri destination, IListenerCircuit circuit,
        IReadOnlyList<Envelope> claimed, ILogger logger, CancellationToken token)
    {
        for (var i = 0; i < claimed.Count; i++)
        {
            if (token.IsCancellationRequested)
            {
                await releaseIncomingAsync(store, destination, rest(claimed, i), logger).ConfigureAwait(false);
                return false;
            }

            try
            {
                await circuit.EnqueueDirectlyAsync([claimed[i]]).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // GH-3680. The rows above are now owned by *this* node, and orphan recovery only ever releases
                // rows owned by a node it has proven to be dead. If the hand-off into the listener fails -- and it
                // absolutely can, because a circuit breaker trip between the page size check and here nulls out the
                // agent's receiver -- then nothing on any node will ever release them again and the messages are
                // lost for the life of the process. Hand ownership back so the next sweep can retry.
                logger.LogError(e,
                    "Error trying to enqueue {Count} recovered messages into the listener for {Destination}. Releasing them back to any node so that they are recovered on a later sweep",
                    claimed.Count - i, destination);

                await releaseIncomingAsync(store, destination, rest(claimed, i), logger).ConfigureAwait(false);
                return false;
            }
        }

        return true;
    }

    private static async Task releaseIncomingAsync(IMessageStore store, Uri destination,
        IReadOnlyList<Envelope> envelopes, ILogger logger)
    {
        try
        {
            await store.ReassignIncomingAsync(TransportConstants.AnyNode, envelopes).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogError(e,
                "Error trying to release {Count} un-enqueued messages for {Destination} back to any node",
                envelopes.Count, destination);
        }
    }

    /// <summary>
    /// GH-6779. Drain the outbox for one destination: claim this node's share a page of
    /// <see cref="DurabilitySettings.RecoveryBatchSize" /> at a time and hand each envelope to the sending agent, page
    /// after page while each comes back full, up to <see cref="DurabilitySettings.OutboxRecoveryMaxPagesPerPass" />
    /// pages and <see cref="DurabilitySettings.ScheduledJobPollingTime" />. A page is claimed only while the sending
    /// agent is not latched and holds fewer than <see cref="DurabilitySettings.OutboxRecoveryMaxInFlight" /> envelopes
    /// in memory (<see cref="ISendingQueueDepth" />); while it holds more, the drain waits for it to send them, so a
    /// destination slower than the claim loop never has more than about that plus one page of recovered envelopes in
    /// memory.
    /// </summary>
    /// <param name="runtime">
    /// GH-6996. The runtime that records a recovered envelope sent through a sending agent with no outbox behind it, and
    /// moves one its transport can never send to dead letter storage. Null records nothing and leaves such an envelope
    /// in the outbox
    /// </param>
    public static async Task<RecoveryDrainResult> DrainOutgoingAsync(IMessageStore store, ISendingAgent sendingAgent,
        DurabilitySettings settings, ILogger logger, RecoveryLanes? lanes, CancellationToken token,
        IWolverineRuntime? runtime = null)
    {
        var result = await RecoveryDrain.RunAsync(
                t => takeOutgoingPageAsync(store, sendingAgent, settings.AssignedNodeNumber, settings.RecoveryBatchSize,
                    settings, logger, lanes, runtime, t),
                settings.OutboxRecoveryMaxPagesPerPass, settings.ScheduledJobPollingTime,
                () => OutgoingRoom(sendingAgent, settings), token)
            .ConfigureAwait(false);

        logger.LogDebug(
            "Outbox recovery for {Destination} took {Pages} page(s) and {Count} messages and stopped on {Reason}",
            sendingAgent.Destination, result.Pages, result.Taken, result.StoppedBy);

        return result;
    }

    /// <summary>
    /// GH-6779. Whether outbox recovery may claim another page for this sending agent: not while it is latched, and not
    /// while it holds <see cref="DurabilitySettings.OutboxRecoveryMaxInFlight" /> envelopes or more. An agent that
    /// cannot say how many it holds is only checked for the latch
    /// </summary>
    internal static RecoveryRoom OutgoingRoom(ISendingAgent sendingAgent, DurabilitySettings settings)
    {
        if (sendingAgent.Latched) return RecoveryRoom.Closed;

        if (sendingAgent is ISendingQueueDepth depth && depth.QueueDepth >= settings.OutboxRecoveryMaxInFlight)
        {
            return RecoveryRoom.Full;
        }

        return RecoveryRoom.Available;
    }

    /// <summary>
    /// Claim one page of this node's share of the outbox for one destination and hand each envelope to its sending
    /// agent. A stop part way through, or a sending agent that throws, releases the envelopes it never got for any node
    /// to recover.
    /// </summary>
    public static Task RecoverOutgoingAsync(IMessageStore store, ISendingAgent sendingAgent, int nodeNumber,
        ILogger logger, RecoveryLanes? lanes, CancellationToken token, IWolverineRuntime? runtime = null)
    {
        return takeOutgoingPageAsync(store, sendingAgent, nodeNumber, 0, runtime?.DurabilitySettings, logger, lanes,
            runtime, token);
    }

    private static async Task<RecoveryPage> takeOutgoingPageAsync(IMessageStore store, ISendingAgent sendingAgent,
        int nodeNumber, int pageSize, DurabilitySettings? settings, ILogger logger, RecoveryLanes? lanes,
        IWolverineRuntime? runtime, CancellationToken token)
    {
        // It's possible that this could happen between the work being issued and run
        if (sendingAgent.Latched)
        {
            return RecoveryPage.Halt(pageSize, 0);
        }

        var (loaded, expired, good) = lanes == null
            ? await claimOutgoingAsync(store, sendingAgent, nodeNumber).ConfigureAwait(false)
            : await lanes.ClaimAsync(() => claimOutgoingAsync(store, sendingAgent, nodeNumber), token)
                .ConfigureAwait(false);

        // GH-6996. A sending agent with no outbox behind it is not asked to take these: it retries a failed send in
        // memory and then drops it, so the row has to stay until the destination has the message
        if (!sendingAgent.IsDurable && good.Length > 0 && confirmingSenderFor(sendingAgent) is { } sender)
        {
            return await sendConfirmedAsync(store, sendingAgent, sender, good, loaded, expired.Length, pageSize,
                settings, logger, runtime, token).ConfigureAwait(false);
        }

        for (var i = 0; i < good.Length; i++)
        {
            if (token.IsCancellationRequested)
            {
                await releaseOutgoingAsync(store, sendingAgent, good[i..], logger).ConfigureAwait(false);
                return RecoveryPage.Halt(pageSize, loaded);
            }

            var envelope = good[i];

            // The sender wire tap is an in-memory-only reference that does not survive
            // persistence, so a recovered outgoing envelope has none. Re-attach it from
            // the sending agent's endpoint so RecordSuccessAsync still fires when the
            // recovered message is sent. See GH-3263.
            envelope.WireTap ??= sendingAgent.Endpoint.WireTap;

            // The originating store is an in-memory-only reference too, for exactly the same
            // reason, and losing it is worse than losing the wire tap: DelegatingMessageOutbox
            // routes every acknowledgement on envelope.Store and falls back to the MAIN store
            // when it is null. An envelope recovered from an ancillary store would therefore be
            // deleted from the main store's outgoing table -- a no-op -- leaving the ancillary
            // row in place to be recovered, sent and handled again on every single restart.
            // Harmless for the main store, where _store.Outbox is already the fallback.
            // This is the outgoing twin of the stamp incoming recovery has applied
            // since GH-2318. See GH-4417.
            envelope.Store ??= store;

            try
            {
                await sendingAgent.EnqueueOutgoingAsync(envelope).ConfigureAwait(false);

                // GH-6014. A durable agent deletes the row once the envelope is sent. Any other agent never touches the
                // outbox, so the row would stay, owned by this node, to be recovered and sent again on every later
                // recovery. It has been handed off now, so it goes. GH-6996: Wolverine's own broker sending agents never
                // get here (see sendConfirmedAsync); this is for an agent recovery cannot send through, like a local queue
                if (!sendingAgent.IsDurable)
                {
                    await store.Outbox.DeleteOutgoingAsync(envelope).ConfigureAwait(false);
                }
            }
            catch (Exception e)
            {
                // The sending agent may have this one, but it never saw the rest
                logger.LogError(e,
                    "Error trying to send recovered outgoing message {EnvelopeId} to {Destination}. Releasing the {Count} messages after it back to any node",
                    envelope.Id, sendingAgent.Destination, good.Length - i - 1);
                await releaseOutgoingAsync(store, sendingAgent, good[(i + 1)..], logger).ConfigureAwait(false);
                return RecoveryPage.Halt(pageSize, loaded);
            }
        }

        if (loaded > 0)
        {
            logger.LogInformation(
                "Recovered {Count} messages from outbox for destination {Destination} while discarding {ExpiredCount} expired messages",
                good.Length, sendingAgent.Destination, expired.Length);
        }

        return new RecoveryPage(pageSize, loaded);
    }

    /// <summary>
    /// GH-6996. The transport sender behind a sending agent with no outbox, which recovery sends through itself so that it
    /// knows whether the destination took each envelope. Null for an agent that is not one of Wolverine's broker sending
    /// agents, like a local queue or a test stub, which keeps the hand-off
    /// </summary>
    private static ISender? confirmingSenderFor(ISendingAgent sendingAgent)
    {
        return sendingAgent switch
        {
            SendingAgent agent => agent.Sender,
            InlineSendingAgent agent => agent.Sender,
            _ => null
        };
    }

    /// <summary>
    /// GH-6996. Send this node's claim on one page straight through the destination's transport sender, the way the
    /// <see cref="DurabilityMode.ServerlessWithOutbox" /> inline send does, and retire a row only once the broker has
    /// accepted its envelope (or it went to dead letter storage because no transport can ever send it). An inline or
    /// buffered sending agent has no outbox behind it: a send it fails is retried in memory and then dropped, so handing
    /// it the envelope and deleting the row lost the message whenever the broker refused it. The first send that fails
    /// releases its rows and every row after it back to any node, and ends the pass, so a destination that refuses costs
    /// one failed send per recovery poll (<see cref="DurabilitySettings.ScheduledJobPollingTime" />)
    /// </summary>
    private static async Task<RecoveryPage> sendConfirmedAsync(IMessageStore store, ISendingAgent sendingAgent,
        ISender sender, Envelope[] good, int loaded, int expiredCount, int pageSize, DurabilitySettings? settings,
        ILogger logger, IWolverineRuntime? runtime, CancellationToken token)
    {
        // A batching sender takes a batch in one broker round trip. Any other sender is asked for one envelope at a time,
        // so a broker that refuses costs one failed send rather than one for every envelope of the page
        var chunkSize = sender is BatchedSender or TenantedSender
            ? Math.Max(1, sendingAgent.Endpoint.MessageBatchSize)
            : 1;

        var settled = 0;
        for (var start = 0; start < good.Length; start += chunkSize)
        {
            if (token.IsCancellationRequested)
            {
                await releaseOutgoingAsync(store, sendingAgent, good[start..], logger).ConfigureAwait(false);
                return RecoveryPage.Halt(pageSize, loaded);
            }

            var chunk = good[start..Math.Min(good.Length, start + chunkSize)];
            var toSend = new List<Envelope>(chunk.Length);
            var done = new List<Envelope>(chunk.Length);
            var failed = new List<Envelope>();
            Exception? failure = null;

            foreach (var envelope in chunk)
            {
                prepareRecoveredForSend(envelope, sendingAgent, store);

                // GH-5196. No retry can find a tenant nobody registered
                var unknownTenant = UnknownBrokerTenants.Check(sender, envelope);
                if (unknownTenant == null)
                {
                    toSend.Add(envelope);
                }
                else if (await tryDeadLetterAsync(runtime, store, envelope, unknownTenant, logger).ConfigureAwait(false))
                {
                    done.Add(envelope);
                }
                else
                {
                    failed.Add(envelope);
                    failure ??= unknownTenant;
                }
            }

            if (toSend.Count > 0)
            {
                var result = await sendToBrokerAsync(sender, toSend, settings).ConfigureAwait(false);
                foreach (var envelope in toSend)
                {
                    if (result.WasAccepted(envelope))
                    {
                        runtime?.MessageTracking.Sent(envelope);
                        done.Add(envelope);
                    }
                    else if (result.IsSerializationFailure(envelope, out var unsendable) &&
                             await tryDeadLetterAsync(runtime, store, envelope, unsendable, logger).ConfigureAwait(false))
                    {
                        done.Add(envelope);
                    }
                    else
                    {
                        failed.Add(envelope);
                        failure ??= result.Exception;
                    }
                }
            }

            if (done.Count > 0)
            {
                await deleteSettledAsync(store, sendingAgent, done, logger).ConfigureAwait(false);
                settled += done.Count;
            }

            if (failed.Count > 0)
            {
                var rest = good[(start + chunk.Length)..];
                logger.LogError(failure,
                    "Unable to send {Count} recovered outgoing message(s) to {Destination}. They and the {Rest} messages after them are left in the outbox for any node to recover on a later pass",
                    failed.Count, sendingAgent.Destination, rest.Length);

                await releaseOutgoingAsync(store, sendingAgent, [..failed, ..rest], logger).ConfigureAwait(false);
                return RecoveryPage.Halt(pageSize, loaded);
            }
        }

        logger.LogInformation(
            "Recovered {Count} messages from outbox for destination {Destination} while discarding {ExpiredCount} expired messages",
            settled, sendingAgent.Destination, expiredCount);

        return new RecoveryPage(pageSize, loaded);
    }

    private static void prepareRecoveredForSend(Envelope envelope, ISendingAgent sendingAgent, IMessageStore store)
    {
        // In-memory-only references that do not survive persistence. See GH-3263 and GH-4417
        envelope.WireTap ??= sendingAgent.Endpoint.WireTap;
        envelope.Store ??= store;

        // What the sending agent would have set before sending it
        envelope.Status = EnvelopeStatus.Outgoing;
        envelope.ReplyUri ??= sendingAgent.ReplyUri;
    }

    private static async Task<InlineSendResult> sendToBrokerAsync(ISender sender, IReadOnlyList<Envelope> envelopes,
        DurabilitySettings? settings)
    {
        try
        {
            // Bounded only under ServerlessWithOutbox, like any other inline send there (GH-6562)
            return await sender.SendToBrokerAsync(envelopes, settings?.EffectiveInlineSendTimeout,
                settings?.Clock ?? TimeProvider.System).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // The grouped send reports failures rather than throwing, so this is unexpected. Nothing counts as sent
            var result = new InlineSendResult();
            foreach (var envelope in envelopes) result.Fail(envelope, e);
            return result;
        }
    }

    private static async Task<bool> tryDeadLetterAsync(IWolverineRuntime? runtime, IMessageStore store,
        Envelope envelope, Exception exception, ILogger logger)
    {
        // Without a runtime there is nowhere to record it, so the row stays in the outbox
        if (runtime == null) return false;

        return await UnsendableOutgoingEnvelopes.TryMoveToDeadLetterStorageAsync(runtime, store, envelope, exception,
            logger).ConfigureAwait(false);
    }

    private static async Task deleteSettledAsync(IMessageStore store, ISendingAgent sendingAgent,
        List<Envelope> envelopes, ILogger logger)
    {
        try
        {
            await store.Outbox.DeleteOutgoingAsync(envelopes.ToArray()).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // Already sent (or dead lettered), so the worst case is a second send once these rows are recovered again,
            // which at-least-once delivery allows
            logger.LogError(e,
                "Unable to delete the outbox rows of {Count} recovered messages already sent to {Destination}. They may be sent again",
                envelopes.Count, sendingAgent.Destination);
        }
    }

    private static async Task<(int Loaded, Envelope[] Expired, Envelope[] Good)> claimOutgoingAsync(
        IMessageStore store, ISendingAgent sendingAgent, int nodeNumber)
    {
        var outgoing = await store.Outbox.LoadOutgoingAsync(sendingAgent.Destination).ConfigureAwait(false);

        // GH-6779. The last page of a drain is usually empty, and there is nothing to claim
        if (outgoing.Count == 0) return (0, [], []);

        var expiredList = new List<Envelope>();
        var goodList = new List<Envelope>();
        foreach (var envelope in outgoing)
        {
            if (envelope.IsExpired())
            {
                expiredList.Add(envelope);
            }
            else
            {
                goodList.Add(envelope);
            }
        }

        var expired = expiredList.ToArray();
        var good = goodList.ToArray();

        await store.Outbox.DiscardAndReassignOutgoingAsync(expired, good, nodeNumber).ConfigureAwait(false);

        // GH-6200. Send what this node now owns, as it is now. In a store that cancels and reschedules scheduled
        // messages in its outbox, an unowned row may have been deleted or rewritten after it was read above and before
        // the claim, and the copy read above must not go out
        if (good.Length > 0 && store.Outbox is IOutboxScheduledMessages scheduledOutbox)
        {
            var claimed = await scheduledOutbox.LoadClaimedOutgoingAsync(good, nodeNumber).ConfigureAwait(false);
            good = claimed as Envelope[] ?? claimed.ToArray();
        }

        return (outgoing.Count, expired, good);
    }

    private static async Task releaseOutgoingAsync(IMessageStore store, ISendingAgent sendingAgent,
        Envelope[] envelopes, ILogger logger)
    {
        if (envelopes.Length == 0)
        {
            return;
        }

        try
        {
            await store.Outbox.DiscardAndReassignOutgoingAsync([], envelopes, TransportConstants.AnyNode)
                .ConfigureAwait(false);
        }
        catch (Exception e)
        {
            logger.LogError(e,
                "Error trying to release {Count} unsent outgoing messages for {Destination} back to any node",
                envelopes.Length, sendingAgent.Destination);
        }
    }

    private static IReadOnlyList<Envelope> rest(IReadOnlyList<Envelope> envelopes, int start)
    {
        if (start == 0)
        {
            return envelopes;
        }

        var list = new List<Envelope>(envelopes.Count - start);
        for (var i = start; i < envelopes.Count; i++)
        {
            list.Add(envelopes[i]);
        }

        return list;
    }
}
