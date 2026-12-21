using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.Runtime.Scheduled;

/// <summary>
/// GH-6187. The messages this process handed to a message broker to schedule natively and that are not due yet.
/// Wolverine keeps nothing else about them once the broker has them, so this is what lets cancelling and
/// rescheduling report them as not cancellable instead of pretending, and what a transport that supports native
/// cancellation (<see cref="ISupportNativeScheduledCancellation"/>) binds its handle to.
/// </summary>
/// <remarks>
/// A message is remembered when it is routed, so a message whose handler rolls back can still be remembered until
/// its time passes. The memory is bounded: at <see cref="MaximumTracked"/> messages, due ones are dropped first and
/// then nothing more is remembered until there is room. It lives only in this process. GH-3475: when the main
/// message store keeps the broker's handles too (<see cref="INativeScheduledMessageStore"/>), a handle bound by any
/// node, before or after a restart, is found there.
/// </remarks>
internal class NativeScheduledMessages
{
    public const int MaximumTracked = 10_000;

    /// <summary>
    /// GH-3475. How often binding a handle also clears the store's rows for messages that are already due
    /// </summary>
    internal static readonly TimeSpan DueCleanupInterval = TimeSpan.FromMinutes(1);

    private readonly ConcurrentDictionary<Guid, NativeScheduledMessage> _messages = new();
    private readonly DurabilitySettings _settings;
    private readonly ILogger _logger;
    private readonly Func<INativeScheduledMessageStore?> _storage;
    private int _warnedFull;
    private long _lastDueCleanupTicks;

    public NativeScheduledMessages(DurabilitySettings settings, ILogger logger) : this(settings, logger, () => null)
    {
    }

    public NativeScheduledMessages(DurabilitySettings settings, ILogger logger,
        Func<INativeScheduledMessageStore?> storage)
    {
        _settings = settings;
        _logger = logger;
        _storage = storage;
    }

    public int Count => _messages.Count;

    /// <summary>
    /// GH-3475. Where the broker's handles are kept for every node. The null store without a message store, or when
    /// no transport asked for it
    /// </summary>
    internal INativeScheduledMessageStore Store
    {
        get
        {
            if (!_settings.TrackNativeScheduledMessages) return NullNativeScheduledMessageStore.Instance;

            try
            {
                return _storage() ?? NullNativeScheduledMessageStore.Instance;
            }
            catch (Exception)
            {
                return NullNativeScheduledMessageStore.Instance;
            }
        }
    }

    /// <summary>
    /// Remember an envelope routed to a broker to be scheduled natively. Anything not bound for a broker is ignored
    /// </summary>
    public NativeScheduledMessage? Record(Envelope envelope)
    {
        if (!envelope.ScheduledTime.HasValue || envelope.Destination == null) return null;
        if (envelope.Destination.Scheme == TransportConstants.Local) return null;

        var now = _settings.Clock.GetUtcNow();
        if (_messages.Count >= MaximumTracked)
        {
            prune(now);

            if (_messages.Count >= MaximumTracked)
            {
                if (Interlocked.Exchange(ref _warnedFull, 1) == 0)
                {
                    _logger.LogWarning(
                        "Wolverine is already remembering {Count} natively scheduled messages, so it will not remember more until some are due. Cancelling or rescheduling will not report the ones it does not remember",
                        MaximumTracked);
                }

                return null;
            }
        }

        var message = describe(envelope);
        _messages[envelope.Id] = message;
        return message;
    }

    private static NativeScheduledMessage describe(Envelope envelope)
    {
        return new NativeScheduledMessage(envelope.Id, envelope.Destination!, envelope.ScheduledTime!.Value)
        {
            MessageType = envelope.MessageType,
            GroupId = envelope.GroupId,
            TenantId = envelope.TenantId,
            SagaId = envelope.SagaId
        };
    }

    /// <summary>
    /// The remembered message for this envelope id, so a transport can bind the broker's handle to it once sent
    /// </summary>
    public bool TryFind(Guid envelopeId, out NativeScheduledMessage message)
    {
        if (_messages.TryGetValue(envelopeId, out var found))
        {
            message = found;
            return true;
        }

        message = default!;
        return false;
    }

    public void Forget(Guid envelopeId) => _messages.TryRemove(envelopeId, out _);

    /// <summary>
    /// GH-3475. A transport that supports native cancellation binds the broker's handle, and itself, to the message
    /// once it has really been scheduled in the broker. A message routed by another process, or one that was not
    /// remembered when it was routed, is remembered from here on. With a message store that keeps handles, the
    /// handle and a copy of the envelope are kept there too, so any node can cancel or reschedule it.
    /// </summary>
    /// <remarks>
    /// Never throws for the store: the broker already has the message, and failing the send now would only make the
    /// outbox schedule it a second time. A handle the store could not keep can still be cancelled from this process
    /// </remarks>
    public async Task BindAsync(Envelope envelope, object nativeHandle, ISupportNativeScheduledCancellation canceller,
        CancellationToken token)
    {
        if (!envelope.ScheduledTime.HasValue || envelope.Destination == null) return;

        if (!_messages.TryGetValue(envelope.Id, out var message))
        {
            message = Record(envelope) ?? describe(envelope);
        }

        try
        {
            // Kept so the message can be scheduled again for a new time
            message.SerializedEnvelope = EnvelopeSerializer.Serialize(envelope);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Unable to keep a copy of natively scheduled message {EnvelopeId}, so it cannot be rescheduled",
                envelope.Id);
        }

        message.NativeHandle = nativeHandle;
        message.Canceller = canceller;

        var store = Store;
        if (!store.Enabled) return;

        try
        {
            await store.StoreNativeScheduledAsync(message, token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e,
                "Unable to keep the handle on natively scheduled message {EnvelopeId} to {Destination} in the message store. Only this process can cancel or reschedule it",
                envelope.Id, envelope.Destination);
        }

        await clearDueRowsAsync(store, token).ConfigureAwait(false);
    }

    private async Task clearDueRowsAsync(INativeScheduledMessageStore store, CancellationToken token)
    {
        // GH-6821: paces real database cleanups, so monotonic system time; what is due is decided by the app clock below
        var now = TimeProvider.System.GetTimestamp();
        var last = Interlocked.Read(ref _lastDueCleanupTicks);
        if (last != 0 && TimeProvider.System.GetElapsedTime(last, now) < DueCleanupInterval) return;
        if (Interlocked.CompareExchange(ref _lastDueCleanupTicks, now, last) != last) return;

        try
        {
            await store.DeleteDueNativeScheduledAsync(_settings.Clock.GetUtcNow(), token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Unable to clear the handles on natively scheduled messages that are already due");
        }
    }

    /// <summary>
    /// The remembered messages that match and are still waiting at <paramref name="now"/>. A remembered message whose
    /// time has passed is in the broker's hands, so it is forgotten here
    /// </summary>
    public IReadOnlyList<NativeScheduledMessage> Matching(ScheduledMessageQuery query, DateTimeOffset now)
    {
        if (_messages.IsEmpty) return [];

        prune(now);

        var list = new List<NativeScheduledMessage>();
        foreach (var message in _messages.Values)
        {
            if (factsFor(message).Matches(query)) list.Add(message);
        }

        return list;
    }

    private static ScheduledMessageFacts factsFor(NativeScheduledMessage message)
    {
        return new ScheduledMessageFacts(message.EnvelopeId, null, message.MessageType,
            message.ScheduledTime, message.GroupId, message.TenantId, message.SagaId, message.Destination);
    }

    private void prune(DateTimeOffset now)
    {
        foreach (var pair in _messages)
        {
            if (pair.Value.ScheduledTime <= now)
            {
                _messages.TryRemove(pair);
            }
        }

        if (_messages.Count < MaximumTracked) Interlocked.Exchange(ref _warnedFull, 0);
    }

    /// <summary>
    /// GH-3475. What this process remembers, joined with what the message store keeps for every node. A handle in
    /// the store wins over what this process remembers: another node may have sent the message, or rescheduled it under
    /// a new handle
    /// </summary>
    /// <param name="forgetDue">GH-6222. False to only read, leaving the store's rows for messages already due alone</param>
    internal async Task<IReadOnlyList<NativeScheduledMessage>> CandidatesAsync(IWolverineRuntime runtime,
        ScheduledMessageQuery query, DateTimeOffset now, CancellationToken token, bool forgetDue = true)
    {
        var remembered = Matching(query, now);

        var store = Store;
        if (!store.Enabled) return remembered;

        var candidates = new Dictionary<Guid, NativeScheduledMessage>();
        foreach (var message in remembered) candidates[message.EnvelopeId] = message;

        try
        {
            var kept = await store.FindNativeScheduledAsync(query, token).ConfigureAwait(false);
            var due = new List<Guid>();

            foreach (var message in kept)
            {
                if (message.ScheduledTime <= now)
                {
                    due.Add(message.EnvelopeId);
                    continue;
                }

                if (!factsFor(message).Matches(query)) continue;

                // The store is the cluster's picture: another node may have rescheduled the message under a new
                // handle since this one bound it. The sender this process bound still reaches the same entity
                if (candidates.TryGetValue(message.EnvelopeId, out var known))
                {
                    message.Canceller ??= known.Canceller;
                }

                candidates[message.EnvelopeId] = message;
            }

            if (forgetDue && due.Count > 0)
            {
                await store.DeleteNativeScheduledAsync(due.ToArray(), token).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            runtime.Logger.LogError(e,
                "Unable to read the handles on natively scheduled messages from the message store. Only the ones this process remembers can be changed");
        }

        return candidates.Values.ToList();
    }

    /// <summary>
    /// Cancel the matching messages through the broker where its sender supports native cancellation, and count the
    /// rest as not cancellable
    /// </summary>
    /// <param name="outbox">GH-6200. What the outbox already answered for, left out here</param>
    public async Task<ScheduledMessageChangeResult> TryCancelAsync(IWolverineRuntime runtime,
        ScheduledMessageQuery query, DateTimeOffset now, CancellationToken token,
        OutboxScheduledMessages.Outcome? outbox = null)
    {
        var matches = without(await CandidatesAsync(runtime, query, now, token).ConfigureAwait(false), outbox);
        if (matches.Count == 0) return ScheduledMessageChangeResult.None;

        var cancelled = 0;
        var tooLate = 0;
        var notCancellable = 0;
        var finished = new List<Guid>();

        foreach (var message in matches)
        {
            var canceller = message.Canceller ?? findCanceller(runtime, message.Destination, message.TenantId);
            if (canceller == null)
            {
                notCancellable++;
                continue;
            }

            try
            {
                if (await canceller.TryCancelScheduledAsync(message, token).ConfigureAwait(false))
                {
                    cancelled++;
                    finished.Add(message.EnvelopeId);
                }
                else if (message.NativeHandle == null)
                {
                    // Not sent to the broker yet, so there is nothing there to cancel
                    notCancellable++;
                }
                else
                {
                    tooLate++;
                    finished.Add(message.EnvelopeId);
                }
            }
            catch (Exception e)
            {
                runtime.Logger.LogError(e,
                    "Unable to cancel natively scheduled message {EnvelopeId} at {Destination}", message.EnvelopeId,
                    message.Destination);
                notCancellable++;
            }
        }

        await forgetAsync(runtime, finished, token).ConfigureAwait(false);

        return new ScheduledMessageChangeResult
            { Cancelled = cancelled, TooLate = tooLate, NotCancellable = notCancellable };
    }

    /// <summary>
    /// GH-3475. Move the matching messages to <paramref name="newExecutionTime"/> through the broker where the sender
    /// that scheduled them can (<see cref="ISupportNativeScheduledCancellation.TryRescheduleScheduledAsync"/>), and
    /// count the rest as not cancellable. Every match is not cancellable when the transport keeps no handles
    /// </summary>
    /// <param name="outbox">GH-6200. What the outbox already answered for, left out here</param>
    public async Task<ScheduledMessageChangeResult> TryRescheduleAsync(IWolverineRuntime runtime,
        ScheduledMessageQuery query, DateTimeOffset newExecutionTime, DateTimeOffset now, CancellationToken token,
        OutboxScheduledMessages.Outcome? outbox = null)
    {
        var matches = without(await CandidatesAsync(runtime, query, now, token).ConfigureAwait(false), outbox);
        if (matches.Count == 0) return ScheduledMessageChangeResult.None;

        var rescheduled = 0;
        var tooLate = 0;
        var notCancellable = 0;
        var finished = new List<Guid>();

        foreach (var message in matches)
        {
            var canceller = message.NativeHandle == null || message.SerializedEnvelope == null
                ? null
                : message.Canceller ?? findCanceller(runtime, message.Destination, message.TenantId);

            if (canceller == null)
            {
                notCancellable++;
                continue;
            }

            try
            {
                var envelope = EnvelopeSerializer.Deserialize(message.SerializedEnvelope!);
                envelope.Destination ??= message.Destination;
                envelope.ScheduledTime = newExecutionTime.ToUniversalTime();

                var result = await canceller
                    .TryRescheduleScheduledAsync(message, envelope, newExecutionTime, token).ConfigureAwait(false);

                switch (result.Status)
                {
                    case NativeRescheduleStatus.Rescheduled:
                        rescheduled++;
                        await rememberRescheduledAsync(runtime, message, envelope, result.NewHandle!, canceller, token)
                            .ConfigureAwait(false);
                        break;

                    case NativeRescheduleStatus.TooLate:
                        tooLate++;
                        finished.Add(message.EnvelopeId);
                        break;

                    default:
                        notCancellable++;
                        break;
                }
            }
            catch (Exception e)
            {
                runtime.Logger.LogError(e,
                    "Unable to reschedule natively scheduled message {EnvelopeId} at {Destination}",
                    message.EnvelopeId, message.Destination);
                notCancellable++;
            }
        }

        await forgetAsync(runtime, finished, token).ConfigureAwait(false);

        return new ScheduledMessageChangeResult
            { Rescheduled = rescheduled, TooLate = tooLate, NotCancellable = notCancellable };
    }

    // GH-6200. A message the outbox answered for is left out. One still in the outbox but on its way to the broker is
    // only answered for here once the broker has it
    private static IReadOnlyList<NativeScheduledMessage> without(IReadOnlyList<NativeScheduledMessage> matches,
        OutboxScheduledMessages.Outcome? outbox)
    {
        if (outbox == null || matches.Count == 0) return matches;
        if (outbox.Answered.Count == 0 && outbox.BeingSent.Count == 0) return matches;

        return matches.Where(x => outbox.LeavesToBroker(x.EnvelopeId, x.NativeHandle != null)).ToList();
    }

    /// <summary>
    /// GH-6200. Remember the new time of a message that was rescheduled while it still waited in the outbox, so it is
    /// matched by its new time until it reaches the broker
    /// </summary>
    public void Rescheduled(Envelope envelope)
    {
        if (_messages.ContainsKey(envelope.Id)) Record(envelope);
    }

    private async Task rememberRescheduledAsync(IWolverineRuntime runtime, NativeScheduledMessage original,
        Envelope envelope, object newHandle, ISupportNativeScheduledCancellation canceller, CancellationToken token)
    {
        var moved = new NativeScheduledMessage(original.EnvelopeId, original.Destination, envelope.ScheduledTime!.Value)
        {
            MessageType = original.MessageType,
            GroupId = original.GroupId,
            TenantId = original.TenantId,
            SagaId = original.SagaId,
            NativeHandle = newHandle,
            Canceller = original.Canceller ?? canceller,
            SerializedEnvelope = EnvelopeSerializer.Serialize(envelope)
        };

        _messages[moved.EnvelopeId] = moved;

        var store = Store;
        if (!store.Enabled) return;

        try
        {
            await store.StoreNativeScheduledAsync(moved, token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            runtime.Logger.LogError(e,
                "Unable to keep the new handle on rescheduled message {EnvelopeId} in the message store. Only this process can cancel or reschedule it again",
                moved.EnvelopeId);
        }
    }

    private async Task forgetAsync(IWolverineRuntime runtime, List<Guid> envelopeIds, CancellationToken token)
    {
        if (envelopeIds.Count == 0) return;

        foreach (var id in envelopeIds) Forget(id);

        var store = Store;
        if (!store.Enabled) return;

        try
        {
            await store.DeleteNativeScheduledAsync(envelopeIds.ToArray(), token).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            runtime.Logger.LogWarning(e,
                "Unable to remove the handles on {Count} cancelled natively scheduled message(s) from the message store",
                envelopeIds.Count);
        }
    }

    /// <summary>
    /// GH-6222. A natively scheduled message as a listed row: cancellable only when the broker's handle is known and the
    /// sender that scheduled it, or the destination's sender, supports native cancellation
    /// </summary>
    internal static ScheduledMessageSummary ToSummary(IWolverineRuntime runtime, NativeScheduledMessage message)
    {
        var summary = factsFor(message).ToSummary(default, 0);
        summary.Source = ScheduledMessageSource.Native;
        summary.IsCancellable = message.NativeHandle != null &&
                                (message.Canceller ?? findCanceller(runtime, message.Destination, message.TenantId)) !=
                                null;

        return summary;
    }

    private static ISupportNativeScheduledCancellation? findCanceller(IWolverineRuntime runtime, Uri destination,
        string? tenantId)
    {
        ISendingAgent agent;
        try
        {
            agent = runtime.Endpoints.GetOrBuildSendingAgent(destination);
        }
        catch (Exception)
        {
            return null;
        }

        return NativeScheduledCancellation.FindFor(agent, tenantId);
    }
}

internal static class NativeScheduledCancellation
{
    /// <summary>
    /// The native cancellation behind a sending agent, if its sender, or the protocol behind its batched sender,
    /// supports it. GH-3475: behind a broker per tenant, the tenant's own sender
    /// </summary>
    public static ISupportNativeScheduledCancellation? FindFor(ISendingAgent agent, string? tenantId = null)
    {
        if (agent is ISupportNativeScheduledCancellation direct) return direct;

        var sender = agent switch
        {
            SendingAgent sendingAgent => sendingAgent.Sender,
            InlineSendingAgent inlineAgent => inlineAgent.Sender,
            _ => null
        };

        if (sender is TenantedSender tenanted)
        {
            sender = tenanted.TrySenderForTenant(tenantId);
        }

        return sender switch
        {
            ISupportNativeScheduledCancellation cancellation => cancellation,
            BatchedSender batched => batched.Protocol as ISupportNativeScheduledCancellation,
            _ => null
        };
    }
}
