using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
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
/// then nothing more is remembered until there is room. It lives only in this process.
/// </remarks>
internal class NativeScheduledMessages
{
    public const int MaximumTracked = 10_000;

    private readonly ConcurrentDictionary<Guid, NativeScheduledMessage> _messages = new();
    private readonly DurabilitySettings _settings;
    private readonly ILogger _logger;
    private int _warnedFull;

    public NativeScheduledMessages(DurabilitySettings settings, ILogger logger)
    {
        _settings = settings;
        _logger = logger;
    }

    public int Count => _messages.Count;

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

        var message = new NativeScheduledMessage(envelope.Id, envelope.Destination, envelope.ScheduledTime.Value)
        {
            MessageType = envelope.MessageType,
            GroupId = envelope.GroupId,
            TenantId = envelope.TenantId,
            SagaId = envelope.SagaId
        };

        _messages[envelope.Id] = message;
        return message;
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
    /// remembered when it was routed, is remembered from here on
    /// </summary>
    public void Bind(Envelope envelope, object nativeHandle, ISupportNativeScheduledCancellation canceller)
    {
        if (!_messages.TryGetValue(envelope.Id, out var message))
        {
            message = Record(envelope);
            if (message == null) return;
        }

        message.NativeHandle = nativeHandle;
        message.Canceller = canceller;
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
            var facts = new ScheduledMessageFacts(message.EnvelopeId, null, message.MessageType,
                message.ScheduledTime, message.GroupId, message.TenantId, message.SagaId, message.Destination);

            if (facts.Matches(query)) list.Add(message);
        }

        return list;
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
    /// Cancel the matching messages through the broker where its sender supports native cancellation, and count the
    /// rest as not cancellable
    /// </summary>
    public async Task<ScheduledMessageChangeResult> TryCancelAsync(IWolverineRuntime runtime,
        ScheduledMessageQuery query, DateTimeOffset now, CancellationToken token)
    {
        var matches = Matching(query, now);
        if (matches.Count == 0) return ScheduledMessageChangeResult.None;

        var cancelled = 0;
        var tooLate = 0;
        var notCancellable = 0;

        foreach (var message in matches)
        {
            var canceller = message.Canceller ?? findCanceller(runtime, message.Destination);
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
                    Forget(message.EnvelopeId);
                }
                else if (message.NativeHandle == null)
                {
                    // Not sent to the broker yet, so there is nothing there to cancel
                    notCancellable++;
                }
                else
                {
                    tooLate++;
                    Forget(message.EnvelopeId);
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

        return new ScheduledMessageChangeResult
            { Cancelled = cancelled, TooLate = tooLate, NotCancellable = notCancellable };
    }

    /// <summary>
    /// Wolverine does not keep a natively scheduled message once the broker has it, so it cannot send it again for a
    /// new time: every match is not cancellable
    /// </summary>
    public ScheduledMessageChangeResult TryReschedule(ScheduledMessageQuery query, DateTimeOffset now)
    {
        var matches = Matching(query, now);
        return matches.Count == 0
            ? ScheduledMessageChangeResult.None
            : new ScheduledMessageChangeResult { NotCancellable = matches.Count };
    }

    private static ISupportNativeScheduledCancellation? findCanceller(IWolverineRuntime runtime, Uri destination)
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

        return NativeScheduledCancellation.FindFor(agent);
    }
}

internal static class NativeScheduledCancellation
{
    /// <summary>
    /// The native cancellation behind a sending agent, if its sender, or the protocol behind its batched sender,
    /// supports it
    /// </summary>
    public static ISupportNativeScheduledCancellation? FindFor(ISendingAgent agent)
    {
        if (agent is ISupportNativeScheduledCancellation direct) return direct;

        var sender = agent switch
        {
            SendingAgent sendingAgent => sendingAgent.Sender,
            InlineSendingAgent inlineAgent => inlineAgent.Sender,
            _ => null
        };

        return sender switch
        {
            ISupportNativeScheduledCancellation cancellation => cancellation,
            BatchedSender batched => batched.Protocol as ISupportNativeScheduledCancellation,
            _ => null
        };
    }
}
