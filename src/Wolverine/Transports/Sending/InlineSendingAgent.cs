using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using JasperFx.Blocks;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Util;

namespace Wolverine.Transports.Sending;

public class InlineSendingAgent : ISendingAgent, IAsyncDisposable, ISendingQueueDepth, IDrainsAtShutdown, IRetriesSendsLater
{
    private readonly ILogger _logger;
    private readonly IMessageTracker _messageLogger;
    private readonly IRetryBlock<Envelope> _sending;
    private readonly DurabilitySettings _settings;
    private readonly IWolverineRuntime? _runtime;
    private readonly SendingFailurePolicies? _sendingFailurePolicies;
    private readonly Func<Envelope, CancellationToken, Task> _send;

    // GH-6779. Sends in progress through this agent, unless its sender counts what it holds itself
    private int _sendingNow;
    private readonly bool _countsOwnSends;
    private readonly ISendingQueueDepth? _senderDepth;

    public InlineSendingAgent(ILogger logger, ISender sender, Endpoint endpoint, IMessageTracker messageLogger,
        DurabilitySettings settings) : this(logger, sender, endpoint, messageLogger, settings, null, null)
    {
    }

    public InlineSendingAgent(ILogger logger, ISender sender, Endpoint endpoint, IMessageTracker messageLogger,
        DurabilitySettings settings, IWolverineRuntime? runtime, SendingFailurePolicies? sendingFailurePolicies)
    {
        _logger = logger;
        Sender = sender;
        _messageLogger = messageLogger;
        _settings = settings;
        Endpoint = endpoint;
        _runtime = runtime;
        _sendingFailurePolicies = sendingFailurePolicies;
        _send = RetryHandlerResolver(endpoint);
        _scheduledRetries = new ScheduledSendRetries(settings, logger, null, e => EnqueueOutgoingAsync(e).AsTask());

        _senderDepth = sender as ISendingQueueDepth;
        _countsOwnSends = !(sender is ISenderRequiresCallback && _senderDepth != null);

        if (settings.UseSyncRetryBlock)
        {
            _sending = new RetryBlockSync<Envelope>(_send, logger, _settings.Cancellation);
        }
        else
        {
            // GH-6779. The asynchronous retry block runs the first attempt inline and queues the retries of a failed
            // one, so QueueDepth counts an envelope waiting there for its next attempt
            var retryBlock = new RetryBlock<Envelope>(sendCountingRetriesAsync, logger, _settings.Cancellation);
            _retryAttempts = retryBlock.MaximumAttempts;
            _sending = retryBlock;
        }
    }

    // GH-6779. Envelopes waiting in the asynchronous retry block for their next attempt, with how many attempts have
    // failed. Touched only when a send fails, or when something is waiting
    private readonly ConcurrentDictionary<Envelope, int> _awaitingRetry = new(ReferenceEqualityComparer.Instance);
    private int _retryingNow;
    private readonly int _retryAttempts;

    private async Task sendCountingRetriesAsync(Envelope envelope, CancellationToken token)
    {
        try
        {
            await _send(envelope, token).ConfigureAwait(false);
        }
        catch
        {
            var failures = _awaitingRetry.AddOrUpdate(envelope, 1, (_, n) => n + 1);
            if (failures == 1) Interlocked.Increment(ref _retryingNow);

            // The inline attempt plus the retry block's own attempts: after this one it gives up on the envelope
            if (failures > _retryAttempts) forgetRetry(envelope);

            throw;
        }

        if (Volatile.Read(ref _retryingNow) > 0) forgetRetry(envelope);
    }

    private void forgetRetry(Envelope envelope)
    {
        if (_awaitingRetry.TryRemove(envelope, out _)) Interlocked.Decrement(ref _retryingNow);
    }

    // GH-4955. The rejection the sending handler met for an envelope, keyed by reference because Envelope's
    // equality is by id. The handler swallows a rejection rather than throwing it, so NEITHER retry block
    // retries it (the asynchronous one would retry three times at 50/100/250 ms and drop the message, the
    // synchronous one four times), and EnqueueOutgoingAsync reads it back to throw it to the caller.
    private readonly ConditionalWeakTable<Envelope, SendRejectedException> _rejections = new();

    public ISender Sender { get; }

    /// <summary>
    ///     GH-6779. The sends in progress through this agent, plus whatever its sender holds when it can say. An inline
    ///     agent waits for each send, so this is the number of callers sending at this moment, plus the envelopes whose
    ///     send failed and that the retry block is holding for another attempt. See <see cref="ISendingQueueDepth" />
    /// </summary>
    public int QueueDepth => Volatile.Read(ref _sendingNow) + Volatile.Read(ref _retryingNow) +
                             (_senderDepth?.QueueDepth ?? 0);

    // A send in progress, or an envelope the retry block holds for its next attempt
    bool IDrainsAtShutdown.IsSending => QueueDepth > 0 || _scheduledRetries.IsHandingOver;

    bool IDrainsAtShutdown.HoldsMessages =>
        _scheduledRetries.Waiting.Any(x => ShutdownDrain.IsWorthKeeping(x, _settings)) || ((IDrainsAtShutdown)this).IsSending;

    // An inline agent is never paused, but messages can wait here for a scheduled retry
    private volatile bool _isLastAttempt;

    bool IDrainsAtShutdown.TryResumeForLastAttempt()
    {
        if (_isLastAttempt || _scheduledRetries.Waiting.Length == 0) return false;

        _isLastAttempt = true;
        _scheduledRetries.SendAllNow();
        return true;
    }

    bool IDrainsAtShutdown.HasGivenUp { get; set; }

    void IDrainsAtShutdown.FlushBatches() => ShutdownDrain.FlushBatches(Sender);

    void IDrainsAtShutdown.WarnAboutUnsentMessages()
    {
        var held = _scheduledRetries.Waiting.Where(x => !ShutdownDrain.IsWolverinesOwn(x)).ToArray();
        ShutdownDrain.LogUnsent(_logger, Destination, QueueDepth + held.Length, held.Length,
            [..held, .._awaitingRetry.Keys]);
    }

    // GH-7145
    private readonly ScheduledSendRetries _scheduledRetries;

    void IRetriesSendsLater.RetryAt(Envelope envelope, DateTimeOffset time) => _scheduledRetries.Add(envelope, time);

    public async ValueTask DisposeAsync()
    {
        (_sending as IDisposable)?.Dispose();

        await Sender.MaybeDisposeAsync().ConfigureAwait(false);
    }

    public Uri Destination => Sender.Destination;
    public Uri? ReplyUri { get; set; }
    public bool Latched => false;
    public bool IsDurable => false;
    public bool SupportsNativeScheduledSend => Sender.SupportsNativeScheduledSend;

    // wall clock: liveness of real I/O, read by health monitoring and idle-sender cleanup on the real clock
    public DateTimeOffset LastMessageSentAt { get; private set; } = DateTimeOffset.UtcNow;

    public async ValueTask EnqueueOutgoingAsync(Envelope envelope)
    {
        setDefaults(envelope);

        // GH-5196. A message for a tenant id the transport does not know is dead lettered, never sent
        var unknownTenant = UnknownBrokerTenants.Check(Sender, envelope);
        if (unknownTenant != null)
        {
            await UnknownBrokerTenants.DeadLetterAsync(_runtime, envelope, unknownTenant, _logger);
            return;
        }

        if (_countsOwnSends) Interlocked.Increment(ref _sendingNow);
        try
        {
            await _sending.PostAsync(envelope);
        }
        finally
        {
            if (_countsOwnSends) Interlocked.Decrement(ref _sendingNow);
        }

        // GH-4955: a refusal by the destination is the caller's to know about. A retry cannot succeed, so the
        // message was not sent and will not be; SendAsync() throws rather than returning as if it had
        if (_rejections.TryGetValue(envelope, out var rejection))
        {
            _rejections.Remove(envelope);
            ExceptionDispatchInfo.Capture(rejection).Throw();
        }

        // wall clock: liveness of real I/O, read by health monitoring and idle-sender cleanup on the real clock
        LastMessageSentAt = DateTimeOffset.UtcNow;
    }

    public ValueTask StoreAndForwardAsync(Envelope envelope)
    {
        return EnqueueOutgoingAsync(envelope);
    }

    /// <summary>
    /// GH-6480. Send this envelope once, right now, and throw if the send fails, instead of handing a failed first
    /// attempt to the retry block. <see cref="EnqueueOutgoingAsync"/> posts to a retry block whose
    /// <c>PostAsync</c> returns normally when the first attempt fails and retries in the background (and drops
    /// the envelope after its last attempt). That is the right shape for an ordinary send, and the wrong one for
    /// a caller that settles something else on the strength of the send: the global-partitioned re-route acks
    /// its SOURCE delivery once this returns, so a failure swallowed here acked the source while the only copy
    /// of the message was in this process's memory. Throwing lets that caller defer the source instead.
    /// </summary>
    /// <remarks>
    /// A sending failure policy that takes the exception still decides what happens to the envelope, exactly as
    /// it does for an ordinary send, and this then returns normally. A refusal by the destination
    /// (GH-4955) throws, as it does from <see cref="EnqueueOutgoingAsync"/>.
    /// </remarks>
    internal async Task SendOrThrowAsync(Envelope envelope)
    {
        setDefaults(envelope);

        // GH-5196. A message for a tenant id the transport does not know is dead lettered, never sent
        var unknownTenant = UnknownBrokerTenants.Check(Sender, envelope);
        if (unknownTenant != null)
        {
            await UnknownBrokerTenants.DeadLetterAsync(_runtime, envelope, unknownTenant, _logger);
            return;
        }

        if (_countsOwnSends) Interlocked.Increment(ref _sendingNow);
        try
        {
            await _send(envelope, _settings.Cancellation).ConfigureAwait(false);
        }
        finally
        {
            if (_countsOwnSends) Interlocked.Decrement(ref _sendingNow);
        }

        if (_rejections.TryGetValue(envelope, out var rejection))
        {
            _rejections.Remove(envelope);
            ExceptionDispatchInfo.Capture(rejection).Throw();
        }

        // wall clock: liveness of real I/O, read by health monitoring and idle-sender cleanup on the real clock
        LastMessageSentAt = DateTimeOffset.UtcNow;
    }

    public Endpoint Endpoint { get; }

    private Func<Envelope, CancellationToken, Task> RetryHandlerResolver(Endpoint endpoint)
    {
        return endpoint.TelemetryEnabled ? sendWithTracing : sendWithOutTracing;
    }

    private async Task sendWithTracing(Envelope e, CancellationToken cancellationToken)
    {
        using var activity = WolverineTracing.StartSending(e);
        try
        {
            //TODO: What about cancellationToken??
            await Sender.SendAsync(e);
            _messageLogger.Sent(e);
            tryReturnToPool(e);
        }
        catch (NotSupportedException)
        {
            // ignore it
        }
        catch (Exception ex)
        {
            if (!await tryHandleSendingFailureAsync(e, ex))
            {
                if (rememberRejection(e, ex))
                {
                    return;
                }

                throw;
            }
        }
        finally
        {
            activity?.Stop();
        }
    }

    private async Task sendWithOutTracing(Envelope e, CancellationToken cancellationToken)
    {
        try
        {
            await Sender.SendAsync(e);
            _messageLogger.Sent(e);
            tryReturnToPool(e);
        }
        catch (Exception ex)
        {
            if (!await tryHandleSendingFailureAsync(e, ex))
            {
                if (rememberRejection(e, ex))
                {
                    return;
                }

                throw;
            }
        }
    }

    // GH-4955: only a rejection is remembered and swallowed here. Every other failure keeps the retry block's
    // own handling, and a sending failure policy that took the exception has already decided what happens to
    // the envelope. Logged at Warning, once: the caller is about to get the exception itself
    private bool rememberRejection(Envelope envelope, Exception exception)
    {
        if (exception is not SendRejectedException rejected)
        {
            return false;
        }

        _logger.LogWarning(rejected,
            "The destination {Destination} refused message {EnvelopeId} ({MessageType}); it will not be retried and the send fails",
            Destination, envelope.Id, envelope.MessageType);

        _rejections.AddOrUpdate(envelope, rejected);
        return true;
    }

    // wolverine#2955: outgoing-envelope pool release. Only fires for envelopes that
    // were acquired from the pool at the MessageRoute.CreateForSending site, i.e.
    // the envelope's FromPool flag is set. Lives in the success branch so a retried
    // envelope (still owned by the retry block) is never returned out from under
    // the retry.
    private void tryReturnToPool(Envelope envelope)
    {
        if (!envelope.FromPool) return;
        if (_runtime is WolverineRuntime runtime)
        {
            runtime.ReleaseInternalEnvelope(envelope, true);
        }
    }

    private async Task<bool> tryHandleSendingFailureAsync(Envelope envelope, Exception exception)
    {
        if (_sendingFailurePolicies == null || !_sendingFailurePolicies.HasAnyRules || _runtime == null)
        {
            return false;
        }

        // The last attempt before the application stops failed. Without a message store no rule can do more for this
        // message than hold it, so that the shutdown's warning names it
        if (_isLastAttempt && _runtime.Storage is NullMessageStore)
        {
            _scheduledRetries.Hold(envelope);
            return true;
        }

        envelope.SendAttempts++;

        var continuation = _sendingFailurePolicies.DetermineAction(exception, envelope, out var match);
        if (continuation == null)
        {
            return false;
        }

        // GH-6681. Say which rule took the failure and what it does
        _logger.SendingFailureRuleApplied(envelope, Destination, match!);

        try
        {
            var lifecycle = new SendingEnvelopeLifecycle(envelope, _runtime, this, null);
            await continuation.ExecuteAsync(lifecycle, _runtime, _runtime.DurabilitySettings.Clock.GetUtcNow(), null);

            // An inline agent cannot be paused, so it has nothing to hold the message for: it is sent again as if no
            // rule had matched
            return continuation is not PauseSendingContinuation { HoldsMessage: true };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error executing sending failure policy for envelope {EnvelopeId}", envelope.Id);
            return false;
        }
    }

    private void setDefaults(Envelope envelope)
    {
        envelope.Status = EnvelopeStatus.Outgoing;
        envelope.OwnerId = _settings.OutgoingOwnerId;
        envelope.ReplyUri ??= ReplyUri;
    }
}
