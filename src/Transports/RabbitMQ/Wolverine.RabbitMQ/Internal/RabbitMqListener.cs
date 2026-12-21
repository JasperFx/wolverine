using JasperFx.Blocks;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Exceptions;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.RabbitMQ.Internal;

internal class RabbitMqInteropFriendlyCallback : IChannelCallback, ISupportDeadLetterQueue
{
    // Matched without the closing quote deliberately -- the tag number sits INSIDE the quotes in the
    // broker's message. See the same constant on RabbitMqChannelCallback.
    private const string UnknownDeliveryTag = "PRECONDITION_FAILED - unknown delivery tag";

    /// <summary>
    /// GH-5797. Pauses between the attempts to publish a dead letter copy, inline. Three attempts in all, the same
    /// budget and pauses the retry block this replaced had.
    /// </summary>
    internal static readonly TimeSpan[] DeadLetterSendPauses =
        [TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100)];

    private readonly IChannelCallback _inner;
    private readonly RabbitMqQueue _deadLetterQueue;
    private readonly bool _keepOriginalMessage;
    private readonly Action<Envelope, IBasicProperties>? _configureMessageCopy;
    private readonly IWolverineRuntime _runtime;
    private readonly ILogger _logger;

    public RabbitMqInteropFriendlyCallback(RabbitMqTransport transport, RabbitMqQueue deadLetterQueue,
        DeadLetterQueue settings, IWolverineRuntime runtime)
    {
        _inner = transport.Callback!;
        _logger = runtime.Logger;
        _deadLetterQueue = deadLetterQueue;
        _keepOriginalMessage = settings.KeepOriginalMessage;
        _configureMessageCopy = settings.ConfigureMessageCopy;
        _runtime = runtime;
    }

    public IHandlerPipeline? Pipeline => _inner.Pipeline;

    public ValueTask CompleteAsync(Envelope envelope)
    {
        return _inner.CompleteAsync(envelope);
    }

    public ValueTask DeferAsync(Envelope envelope)
    {
        return _inner.DeferAsync(envelope);
    }

    public async Task MoveToErrorsAsync(Envelope envelope, Exception exception)
    {
        DeadLetterQueueConstants.StampFailureMetadata(envelope, exception);

        // GH-5797. The copy has to be on the broker before the original is settled. This used to post the copy to a
        // retry block and ack the original straight away: the block's PostAsync returns normally when its first
        // attempt fails (the retries run in the background), and the copy went out on the dead letter queue's
        // ordinary sender, which by default has no publisher confirms. So the original was acked whether or not the
        // copy ever reached the broker. Now the copy goes through the dead letter queue's confirmed sender -- confirm
        // tracking on, mandatory -- and only a confirmed copy lets the original be acked.
        try
        {
            await publishDeadLetterCopyAsync(envelope);
        }
        catch (Exception sendFailure)
        {
            await handBackAsync(envelope, sendFailure);

            // The caller's contract for "nothing was dead lettered and the broker still has the delivery": the error
            // continuation then neither completes the envelope nor records it as dead lettered
            throw new DeadLetterMoveFailedException(
                $"Envelope {envelope.Id} could not be sent to the Rabbit MQ dead letter queue '{_deadLetterQueue.QueueName}'; the original delivery was handed back to the broker to be delivered again",
                sendFailure);
        }

        // GH-3706: settle the ORIGINAL delivery. Unlike its sibling
        // RabbitMqChannelCallback.moveToErrorQueueAsync, this method posts a *copy* to the dead letter queue
        // and stops -- it does not ack or nack the delivery it came from.
        //
        // On the normal error-handling path that is survivable, because MoveToErrorQueue.ExecuteAsync calls
        // lifecycle.CompleteAsync() immediately after MoveToDeadLetterQueueAsync, and so does
        // NoHandlerContinuation. This is the belt to those braces: settle it here so the delivery is not
        // relying on a *later* step in a different layer for the only thing that ever reclaims it. The
        // Acknowledged flag makes the CompleteAsync that follows a no-op rather than a double settle.
        //
        // ACK, not nack. The sibling nacks with requeue: false precisely so the broker's own
        // x-dead-letter-exchange routes the original -- that is native dead lettering, and it sends no copy
        // of its own. This callback has already taken responsibility by sending an enriched copy, so a nack
        // here would either be discarded (InteropFriendly mode removes the DLX argument from the queue) or,
        // under UseEnhancedDeadLettering against a Native-mode queue that still has a DLX, put a SECOND copy
        // in the dead letter queue. Acking settles it exactly once in both shapes.
        if (envelope is RabbitMqEnvelope e && !e.Acknowledged && e.RabbitMqListener.CanSettle(e))
        {
            try
            {
                // Marked before the ack so a later CompleteAsync is a no-op rather than a double settle.
                e.Acknowledged = true;
                e.HasBeenAcked = true;
                await e.DeliveredOn.BasicAckAsync(e.DeliveryTag, false, CancellationToken.None);
            }
            catch (AlreadyClosedException closed) when (closed.Message.Contains(UnknownDeliveryTag))
            {
                // Terminal -- the tag's channel is gone and no retry can succeed. The copy is already in the dead
                // letter queue, so there is nothing left to do.
                _logger.LogInformation(
                    "Encountered an unknown delivery tag while settling a dead lettered message, discarding the envelope");

                // GH-3950: the broker has already closed that channel. Stop feeding it.
                e.RabbitMqListener.QuiesceAfterRejectedSettle(e);
            }
        }
    }

    // Publishes the copy and returns only once the broker has confirmed it. A nack (a full queue refusing it, say) or a
    // return (no queue to route it to) throws, as does a channel or connection that drops before the confirm.
    private async Task publishDeadLetterCopyAsync(Envelope envelope)
    {
        BasicProperties? messageCopy = null;
        byte[]? receivedBody = null;
        if (_keepOriginalMessage)
        {
            var received = (RabbitMqEnvelope)envelope;
            messageCopy = BuildMessageCopy(received.ReceivedProperties!, received.ReceivedExchange,
                received.ReceivedRoutingKey, envelope, _configureMessageCopy);
            receivedBody = received.ReceivedBody;
        }

        for (var attempt = 0;; attempt++)
        {
            try
            {
                // Resolved per attempt, so a sender disposed underneath us is rebuilt (GH-3955)
                var sender = _deadLetterQueue.ResolveConfirmedSender(_runtime);
                if (messageCopy == null)
                {
                    await sender.SendAsync(envelope);
                }
                else
                {
                    await sendMessageCopyAsync(sender, envelope, messageCopy, receivedBody);
                }

                return;
            }
            catch (Exception e) when (attempt < DeadLetterSendPauses.Length && !_runtime.Cancellation.IsCancellationRequested)
            {
                _logger.LogWarning(e,
                    "Error sending envelope {EnvelopeId} to the Rabbit MQ dead letter queue {Queue}, attempt {Attempt}; retrying",
                    envelope.Id, _deadLetterQueue.QueueName, attempt + 1);

                await Task.Delay(DeadLetterSendPauses[attempt], _runtime.Cancellation);
            }
        }
    }

    internal static BasicProperties BuildMessageCopy(IReadOnlyBasicProperties received, string exchange,
        string routingKey, Envelope envelope, Action<Envelope, IBasicProperties>? configureMessageCopy)
    {
        var messageCopy = new BasicProperties(received) { Expiration = null, UserId = null };
        var headers = messageCopy.Headers ??= new Dictionary<string, object?>();

        foreach (var key in DeadLetterQueueConstants.DiagnosticHeaders)
        {
            if (envelope.Headers.TryGetValue(key, out var value))
            {
                headers[key] = value;
            }
        }

        headers[EnvelopeConstants.AttemptsKey] = envelope.Attempts.ToString();
        headers[DeadLetterQueueConstants.OriginalExchangeHeader] = exchange;
        headers[DeadLetterQueueConstants.OriginalRoutingKeyHeader] = routingKey;

        configureMessageCopy?.Invoke(envelope, messageCopy);

        return messageCopy;
    }

    private static ValueTask sendMessageCopyAsync(ISender sender, Envelope envelope, BasicProperties messageCopy,
        byte[]? receivedBody)
    {
        return BrokerAcceptedSend.BrokerSenderFor(sender, envelope) is RabbitMqSender rabbitMqSender
            ? rabbitMqSender.SendCopyAsync(envelope, messageCopy, receivedBody)
            : sender.SendAsync(envelope);
    }

    // The copy is not on the broker, so the original is the only copy left. Give it back to the broker to deliver
    // again rather than leaving it unacked: an unacked delivery holds its prefetch slot until the channel closes, which
    // with PreFetchCount(1) stops the listener altogether.
    private async Task handBackAsync(Envelope envelope, Exception sendFailure)
    {
        if (envelope is not RabbitMqEnvelope e || e.Acknowledged)
        {
            // Already settled -- a durable listener's delivery is acked once it is in the inbox -- so there is nothing
            // to hand back. The continuation does not complete the envelope after the exception that follows.
            _logger.LogError(sendFailure,
                "Could not send envelope {EnvelopeId} to the Rabbit MQ dead letter queue {Queue}, and its delivery was already settled",
                envelope.Id, _deadLetterQueue.QueueName);
            return;
        }

        _logger.LogError(sendFailure,
            "Could not send envelope {EnvelopeId} to the Rabbit MQ dead letter queue {Queue}. It was NOT dead lettered, and is handed back to the broker to be delivered again",
            envelope.Id, _deadLetterQueue.QueueName);

        // A delivery whose channel is gone or replaced is already back on the queue, and its tag means nothing on a
        // later channel. See RabbitMqListener.CanSettle
        if (!e.RabbitMqListener.CanSettle(e)) return;

        try
        {
            // Marked first, so a CompleteAsync that still follows -- the durable receiver's duplicate path settles
            // after a failed move -- is a no-op instead of an ack of a tag the broker no longer knows, which closes
            // the channel
            e.Acknowledged = true;
            e.HasBeenAcked = true;
            await e.DeliveredOn.BasicNackAsync(e.DeliveryTag, false, true, CancellationToken.None);
        }
        catch (Exception nackFailure)
        {
            // Not settled either way, so the broker delivers it again once the channel closes
            _logger.LogError(nackFailure, "Could not hand envelope {EnvelopeId} back to Rabbit MQ", envelope.Id);
        }
    }

    public bool NativeDeadLetterQueueEnabled => true;
}

// GH-6482: ISupportDelayedRequeue -- DeferAsync puts a delivery straight back on the queue, so a source deferred during
// a global partitioning re-route cool-down is held unacked until the cool-down ends instead. The prefetch bounds how
// many are held, and RabbitMQ does not take an unacked delivery back before its consumer timeout (30 minutes by default).
internal class RabbitMqListener : RabbitMqChannelAgent, IListener, ISupportDeadLetterQueue, ISupportMultipleConsumers,
    ISupportDelayedRequeue
{
    private readonly IChannelCallback _callback;
    private readonly CancellationToken _cancellation = CancellationToken.None;
    private readonly ISupportDeadLetterQueue _deadLetterQueueCallback;
    private readonly IReceiver _receiver;
    private readonly IWolverineRuntime _runtime;
    private readonly Lazy<ISender> _sender;
    private readonly RabbitMqTransport _transport;

    // Serializes the three rebuild triggers -- connection recovery, an unexpected channel-only
    // shutdown (#3171), and a channel callback exception (#3391). A burst of callback exceptions
    // otherwise races two rebuilds onto the same channel and leaves duplicate consumers behind.
    private readonly SemaphoreSlim _reconnectLock = new(1, 1);
    private WorkerQueueMessageConsumer? _consumer;
    private string? _consumerId;

    // GH-6028. Set by StopAsync and cleared by CreateAsync, so a broker cancel during an intentional stop, pause or
    // shutdown does not bring the consumer back
    private volatile bool _stopping;

    public RabbitMqListener(IWolverineRuntime runtime,
        RabbitMqQueue queue, RabbitMqTransport transport, IReceiver receiver) : base(
        transport.UseSenderConnectionOnly ? transport.SendingConnection : transport.ListeningConnection,
        runtime.LoggerFactory.CreateLogger<RabbitMqListener>())
    {
        Queue = queue;
        Address = queue.Uri;
        ConsumerAddress = Address;

        _sender = new Lazy<ISender>(() => Queue.ResolveSender(runtime));
        _cancellation.Register(() => { _ = teardownChannel(); });

        _runtime = runtime;
        _transport = transport;
        _receiver = receiver ?? throw new ArgumentNullException(nameof(receiver));

        var useEnhancedOrInterop = Queue.DeadLetterQueue != null &&
                                    (Queue.DeadLetterQueue.Mode == DeadLetterQueueMode.InteropFriendly ||
                                     _transport.UseEnhancedDeadLettering);

        _callback = useEnhancedOrInterop
            ? new RabbitMqInteropFriendlyCallback(_transport, _transport.Queues[Queue.DeadLetterQueue!.QueueName],
                Queue.DeadLetterQueue, _runtime)
            : _transport.Callback!;

        KeepOriginalMessage = Queue.DeadLetterQueue?.KeepOriginalMessage == true;

        _deadLetterQueueCallback = _callback.As<ISupportDeadLetterQueue>();
        // Need to disable this if using WolverineStorage
        NativeDeadLetterQueueEnabled = queue.DeadLetterQueue != null &&
                                       queue.DeadLetterQueue.Mode != DeadLetterQueueMode.WolverineStorage;
    }

    public RabbitMqQueue Queue { get; }

    internal bool KeepOriginalMessage { get; }

    public bool RequiresAckAfterPersistedRetry => true;

    protected override ushort? ConsumerDispatchConcurrency => Queue.ConsumerDispatchConcurrency;

    public async ValueTask StopAsync()
    {
        _stopping = true;

        var consumer = _consumer;
        if (consumer == null)
        {
            return;
        }

        var channel = Channel;
        if (channel != null)
        {
            // GH-5201. Not when a handler running on this consumer's own dispatch stops the listener (an Inline
            // PauseThenRequeue): the cancel-ok cannot be dispatched until that handler returns, so the wait would
            // only run out the whole drain timeout. That stop gets the 6.x cancel. Nor on a channel that has already
            // closed: no cancel-ok can arrive on it, and its unacked deliveries are back on the queue anyway.
            if (!Queue.DrainWaitForPrefetch || consumer.IsDispatchingOnCurrentFlow || !channel.IsOpen)
            {
                // nowait cancel: no cancel-ok, and still-prefetched deliveries are requeued by the
                // broker on channel close.
                foreach (var consumerTag in consumer.ConsumerTags)
                {
                    await channel.BasicCancelAsync(consumerTag, true, default);
                }

                return;
            }

            // Cancel WITHOUT nowait so the broker replies cancel-ok, which the client dispatches only
            // after every prefetched delivery ahead of it in FIFO order. In durable micro-batching mode
            // that only means the deliveries reached the batching channel, so drain that batch too --
            // otherwise the caller latches the receiver first and the batch is redelivered. Bound the
            // wait on the shared drain budget and log-and-continue so an unreachable broker can't abort
            // the caller's stop-and-drain.
            using var cts = new CancellationTokenSource(_runtime.DurabilitySettings.DrainTimeout);
            try
            {
                var cancelled = 0;
                foreach (var consumerTag in consumer.ConsumerTags)
                {
                    await channel.BasicCancelAsync(consumerTag, false, cts.Token);
                    cancelled++;
                }

                await consumer.WaitForCancelOksAsync(cancelled, cts.Token);
                await consumer.DrainBatchedDeliveriesAsync().WaitAsync(cts.Token);
            }
            catch (Exception e)
            {
                Logger.LogWarning(e,
                    "Timed out or errored waiting for prefetched messages to drain at {Uri} during listener stop; continuing shutdown",
                    Address);
            }
        }
    }

    public override async ValueTask DisposeAsync()
    {
        _consumer?.Dispose();
        _consumer = null;

        await base.DisposeAsync();
        
        // Don't dispose _sender.Value — it's a shared sender cached on
        // RabbitMqQueue and reused across listener pause/restart cycles.
    }

    public async Task<bool> TryRequeueAsync(Envelope envelope)
    {
        if (envelope is not RabbitMqEnvelope e)
        {
            return false;
        }

        await e.RabbitMqListener.RequeueAsync(e);
        return true;
    }

    public Uri Address { get; }

    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    public ValueTask CompleteAsync(Envelope envelope)
    {
        return _callback.CompleteAsync(envelope);
    }

    public ValueTask DeferAsync(Envelope envelope)
    {
        return _callback.DeferAsync(envelope);
    }

    public Task MoveToErrorsAsync(Envelope envelope, Exception exception)
    {
        return _deadLetterQueueCallback.MoveToErrorsAsync(envelope, exception);
    }

    public bool NativeDeadLetterQueueEnabled { get; }

    public string? ConsumerId
    {
        get => _consumerId;
        set
        {
            _consumerId = value;

            if (value == null)
            {
                ConsumerAddress = Address;
            }
            else
            {
                ConsumerAddress = new Uri($"{Address}?consumer={_consumerId}");
            }
        }
    }

    public Uri BaseAddress => Queue.Uri;
    public Uri ConsumerAddress { get; private set; }

    public async Task CreateAsync()
    {
        _stopping = false;

        await EnsureInitiated();

        // EnsureInitiated is best-effort and can return without a channel two different ways, so the
        // channel is captured once and checked rather than dereferenced through `Channel!` (GH-3842).
        // Reading the property repeatedly would also race a concurrent rebuild replacing it mid-method.
        var channel = Channel;
        if (channel is null)
        {
            // Disposal during startup is legitimate -- a host that stops while its listeners are still
            // coming up hits this routinely, and there is nothing left to build against.
            if (IsDisposed)
            {
                Logger.LogDebug(
                    "Rabbit MQ listener at {Uri} was disposed while starting up; abandoning listener creation.",
                    Address);
                return;
            }

            // Otherwise EnsureInitiated logged and swallowed a channel-creation failure. Say so here,
            // instead of letting the null surface as a NullReferenceException inside queue declaration.
            throw new InvalidOperationException(
                $"Unable to open a Rabbit MQ channel for listener {Address} (queue '{Queue.QueueName}'). The underlying failure was logged by the channel agent.");
        }

        if (Queue.AutoDelete || _transport.AutoProvision)
        {
            if (!Queue.IsExternallyOwned)
            {
                await Queue.DeclareAsync(channel, Logger);
            }

            if (Queue.DeadLetterQueue != null && Queue.DeadLetterQueue.Mode != DeadLetterQueueMode.WolverineStorage)
            {
                var dlq = _transport.Queues[Queue.DeadLetterQueue.QueueName];
                if (!dlq.IsExternallyOwned)
                {
                    await dlq.DeclareAsync(channel, Logger);
                }
            }
        }

        // GH-5123. Once per queue, and only for a queue Wolverine declared (here, at start up, or by resource setup)
        Queue.WarnIfDurableQuorumQueueHasNoDeliveryLimit(Logger);

        try
        {
            var result = await channel.QueueDeclarePassiveAsync(Queue.QueueName, _cancellation);
            if (Queue.Role == EndpointRole.Application)
            {
                Logger.LogInformation("{Count} messages in queue {QueueName} at listening start up time",
                    result.MessageCount, Queue.QueueName);
            }
        }
        catch (Exception e)
        {
            Logger.LogError(e, "Unable to check the queued count for {QueueName}", Queue.QueueName);
        }

        await channel.BasicQosAsync(0, Queue.PreFetchCount, false, _cancellation);
        await startConsumingAsync(channel);
        _rebuilding = false;

        if (_transport.AutoPingListeners)
        {
            // This is trying to be a forcing function to make the channel really connect
            var ping = Envelope.ForPing(Address);
            await _sender.Value.SendAsync(ping);
        }
    }

    private async Task startConsumingAsync(IChannel channel)
    {
        var mapper = Queue.BuildMapper(_runtime);

        _consumer = new WorkerQueueMessageConsumer(channel, _receiver, Logger, this, mapper, Address, _cancellation);

        await channel.BasicConsumeAsync(Queue.QueueName, false,
            _transport.ConnectionFactory?.ClientProvidedName ?? _runtime.Options.ServiceName, Queue.ConsumerArguments, _consumer,
            _runtime.Cancellation);
    }

    /// <summary>
    /// GH-6028. The broker cancelled this listener's consumer with basic.cancel and left the channel open, so neither
    /// the connection recovery nor the channel-only shutdown rebuild (#3171) will ever run. Register a new consumer:
    /// on the same channel while it is open, otherwise through the full rebuild. Not while the listener is stopping
    /// </summary>
    internal void ConsumeAgainAfterBrokerCancel(WorkerQueueMessageConsumer cancelled, string consumerTag)
    {
        if (IsDisposed || _stopping) return;

        Logger.LogWarning(
            "The Rabbit MQ broker cancelled consumer {ConsumerTag} of the listener at {Uri} (queue '{QueueName}') and left its channel open; registering a new consumer. See GH-6028",
            consumerTag, Address, Queue.QueueName);

        // Not on the client's dispatch thread: registering a consumer awaits a consume-ok that same thread delivers
        _ = Task.Run(async () =>
        {
            try
            {
                await consumeAgainAsync(cancelled);
            }
            catch (Exception e)
            {
                Logger.LogError(e,
                    "Error registering a new consumer for the Rabbit MQ listener at {Uri} after the broker cancelled its consumer",
                    Address);
            }
        });
    }

    private async Task consumeAgainAsync(WorkerQueueMessageConsumer cancelled)
    {
        var rebuild = false;

        await _reconnectLock.WaitAsync();
        try
        {
            // A rebuild already replaced the consumer, or the listener is going away
            if (!ReferenceEquals(_consumer, cancelled) || IsDisposed || _stopping) return;

            var channel = Channel;
            if (channel is { IsOpen: true })
            {
                // The queue may have been deleted out from under the consumer. Declare it again when Wolverine owns
                // that, exactly as starting up does
                if (!Queue.IsExternallyOwned && (Queue.AutoDelete || _transport.AutoProvision))
                {
                    await Queue.DeclareAsync(channel, Logger);
                }

                await startConsumingAsync(channel);

                // Pushes any batched deliveries of the cancelled consumer on to the receiver
                cancelled.Dispose();

                Logger.LogInformation("Registered a new consumer for the Rabbit MQ listener at {Uri} after a broker cancel",
                    Address);
            }
            else
            {
                rebuild = true;
            }
        }
        finally
        {
            _reconnectLock.Release();
        }

        if (rebuild)
        {
            await ReconnectedAsync();
        }
    }

    /// <summary>
    /// Eagerly rebuild the listener after an unexpected channel-only shutdown where the
    /// connection is still alive (#3171). A listener sits blocked on the broker and never
    /// calls EnsureInitiated again on its own, so unlike a sender it cannot heal lazily —
    /// we re-declare and re-consume here. If the whole connection dropped, we let the
    /// ConnectionMonitor recovery path own the rebuild to avoid a double restart.
    /// </summary>
    /// <remarks>
    /// GH-6802. A rebuild whose declaration the broker refuses (403 ACCESS_REFUSED for a user without the configure
    /// permission, 406 for a queue that exists with other arguments) closes the new channel again at once, and that
    /// shutdown came straight back here: measured against a real broker, about 550 rebuilds and 1,600 log lines a
    /// second, forever. The first rebuild after a channel that stayed up is still immediate; a channel that dies
    /// again soon after its rebuild waits on <see cref="ChannelRebuildDelay"/>, and the listener reports
    /// <see cref="TransportConnectionState.Disconnected"/> while it waits
    /// </remarks>
    protected override void HandleUnexpectedChannelShutdown()
    {
        if (!ConnectionIsLive || IsDisposed || _stopping)
        {
            return;
        }

        // A channel that stayed up for a while was healthy, so this is a fresh failure, not the next one in a run
        var rebuiltAt = Interlocked.Read(ref _lastRebuiltAt);
        if (rebuiltAt > 0 && Environment.TickCount64 - rebuiltAt >= (long)StableChannelAge.TotalMilliseconds)
        {
            Interlocked.Exchange(ref _consecutiveChannelFailures, 0);
        }

        _rebuilding = true;

        // One scheduled rebuild at a time. A rebuild the connection recovery retries on its own schedule fails into
        // this method too, and each of those used to start one more rebuild chain of its own
        if (Interlocked.CompareExchange(ref _rebuildPending, 1, 0) != 0) return;

        var attempt = Interlocked.Increment(ref _consecutiveChannelFailures);
        var delay = ChannelRebuildDelay(attempt);

#pragma warning disable VSTHRD110
        Task.Run(async () =>
#pragma warning restore VSTHRD110
        {
            if (delay > TimeSpan.Zero)
            {
                try
                {
                    await Task.Delay(delay, _runtime.Cancellation);
                }
                catch (OperationCanceledException)
                {
                    Interlocked.Exchange(ref _rebuildPending, 0);
                    return;
                }
            }

            // Cleared before the attempt: a refusal closes the new channel while the attempt is still running, and
            // that shutdown has to be able to schedule the next one
            Interlocked.Exchange(ref _rebuildPending, 0);

            if (IsDisposed || _stopping || !ConnectionIsLive) return;

            try
            {
                await ReconnectedAsync();
                Interlocked.Exchange(ref _lastRebuiltAt, Environment.TickCount64);
                Logger.LogInformation(
                    "Rebuilt the Rabbit MQ listener at {Uri} after an unexpected channel shutdown", Address);
            }
            catch (Exception e)
            {
                // The next attempt is driven by the shutdown of the channel this one opened, so only the log is here.
                // The first two failures and every tenth after that at Error, the rest at Debug
                var level = attempt <= 2 || attempt % 10 == 0 ? LogLevel.Error : LogLevel.Debug;
                var next = ChannelRebuildDelay(attempt + 1);

                if (isAccessRefused(e))
                {
                    Logger.Log(level, e,
                        "The Rabbit MQ broker refused the listener at {Uri} access to queue '{Queue}' (403 ACCESS_REFUSED) on rebuild attempt {Attempt}; retrying in {Delay}. Grant the user the configure permission on the queue's name, or, for Wolverine's own reply and control queues, name them inside the permitted pattern with SystemQueuePrefix(), or turn the reply queue off with DisableSystemRequestReplyQueueDeclaration()",
                        Address, Queue.QueueName, attempt, next);
                }
                else
                {
                    Logger.Log(level, e,
                        "Error trying to rebuild the Rabbit MQ listener at {Uri} after an unexpected channel shutdown, on attempt {Attempt}; retrying in {Delay}",
                        Address, attempt, next);
                }
            }
        });
    }

    // GH-6802
    private int _consecutiveChannelFailures;
    private long _lastRebuiltAt;
    private int _rebuildPending;
    private volatile bool _rebuilding;

    /// <summary>
    /// GH-6802. A rebuild opens its new channel before it declares the queue and registers the consumer, so the
    /// channel's own state read Connected for a moment on every refused attempt. A listener is connected only once it
    /// consumes again
    /// </summary>
    public override TransportConnectionState ConnectionState =>
        _rebuilding ? TransportConnectionState.Disconnected : base.ConnectionState;

    /// <summary>
    /// GH-6802. How long a rebuilt channel has to stay up before its next shutdown counts as a fresh failure, with an
    /// immediate rebuild, instead of the next in a run of failures
    /// </summary>
    internal static readonly TimeSpan StableChannelAge = TimeSpan.FromSeconds(30);

    /// <summary>
    /// GH-6802. The wait before channel rebuild attempt <paramref name="attempt"/> (from 1) in a run of failures: none
    /// for the first, then <see cref="ConnectionMonitor.RebuildRetryDelays"/>, then its last value for as long as the
    /// failures go on
    /// </summary>
    internal static TimeSpan ChannelRebuildDelay(int attempt)
    {
        if (attempt <= 1) return TimeSpan.Zero;

        var delays = ConnectionMonitor.RebuildRetryDelays;
        return delays[Math.Min(attempt - 2, delays.Length - 1)];
    }

    private static bool isAccessRefused(Exception e)
    {
        for (var inner = e; inner != null; inner = inner.InnerException)
        {
            if (inner is OperationInterruptedException { ShutdownReason.ReplyCode: 403 }) return true;
        }

        return false;
    }

    /// <summary>
    /// Defer the callback-exception eager restart to the full listener rebuild (#3391). The base
    /// implementation only swaps in a fresh channel, which is enough for a sender but leaves a
    /// listener sitting on an open channel with ZERO consumers while reporting Connected — a
    /// silently dead listener. ReconnectedAsync already does the correct work (cancel any surviving
    /// consumer, tear the channel down, re-declare and re-consume), so we route through it rather
    /// than duplicating a consume path here.
    /// </summary>
    protected override Task restartAfterCallbackExceptionAsync()
    {
        return ReconnectedAsync();
    }

    internal override async Task ReconnectedAsync()
    {
        await _reconnectLock.WaitAsync();
        try
        {
            _rebuilding = true;

            try
            {
                await StopAsync();
            }
            catch (Exception e)
            {
                // The channel may already be dead, in which case cancelling the consumers throws.
                // That's fine — we're about to tear it down and rebuild anyway.
                Logger.LogDebug(e,
                    "Error cancelling consumers on a dead channel for {Uri} during reconnect; continuing with rebuild",
                    Address);
            }

            await teardownChannel();
            await CreateAsync();

            await base.ReconnectedAsync();
        }
        finally
        {
            _reconnectLock.Release();
        }
    }

    public override string ToString()
    {
        return $"RabbitMqListener: {Address}";
    }

    /// <summary>
    /// True only when this delivery can still legitimately be settled -- that is, when the channel it
    /// arrived on is the channel we currently hold AND that channel is still open.
    ///
    /// A bare null check is NOT sufficient here, and using one would silently lose messages. Delivery
    /// tags are scoped to a single channel and restart at 1 on every new one, so a stale tag replayed
    /// against a rebuilt channel settles a completely different, unrelated delivery. The guard predates
    /// GH-3706 and its original rationale was worse still -- acks were cumulative then, so one replayed
    /// stale tag also swept every lower tag on the new channel. Per-message acks narrow the blast radius
    /// to one wrong message; they do not make settling on a replaced channel correct, so the guard stays.
    ///
    /// When this returns false the correct behavior is to do nothing at all. The broker never saw an
    /// ack, so it requeues the delivery on channel close and redelivers it; the durable inbox then
    /// deduplicates it. Retrying the settle instead -- which is what the RetryBlock used to do after
    /// `Channel!` threw a NullReferenceException mid-reconnect -- can never succeed on any later
    /// channel, and just burns the retry budget while the same message cycles round again.
    /// </summary>
    // The channel generation we have already quiesced, so a burst of rejected settles on the same dead
    // channel triggers exactly one rebuild rather than one per envelope.
    private object? _quiescedChannel;

    /// <summary>
    /// GH-3950. Called when the broker rejects a settle with <c>PRECONDITION_FAILED - unknown delivery
    /// tag</c>, which means the broker has ALREADY closed the channel the tag arrived on.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The damage that motivates this is not the rejected tag itself, which Wolverine has always handled.
    /// It is that RabbitMQ.Client races itself while a channel is being torn down with deliveries still in
    /// flight on it: an inbound frame arrives for a channel number just removed from the session map,
    /// <c>SessionManager.Lookup</c> does an indexer read and throws <c>KeyNotFoundException</c>, and the
    /// client escalates that into a library-initiated close of the WHOLE connection (code=541) — every
    /// listener and sender on it, not just this channel.
    /// </para>
    /// <para>
    /// Wolverine cannot catch that; it is thrown on the client's own MainLoop after our ack has already
    /// gone out. What we CAN do is stop feeding a channel we now know is dead: cancel its consumer, tear
    /// it down and rebuild, rather than leaving deliveries streaming into a teardown. This narrows the
    /// window for further frames on the dead channel and gets the listener back on a healthy one sooner.
    /// It does not, and cannot, prevent the connection death that a single rejected tag has already set in
    /// motion.
    /// </para>
    /// </remarks>
    internal void QuiesceAfterRejectedSettle(RabbitMqEnvelope envelope)
    {
        var channel = envelope.DeliveredOn;
        if (channel is null || IsDisposed || _cancellation.IsCancellationRequested)
        {
            return;
        }

        // One rebuild per channel generation. Exchange returns the PREVIOUS value, so the first caller for
        // a given channel sees something else and proceeds; every later one sees its own channel back.
        if (ReferenceEquals(Interlocked.Exchange(ref _quiescedChannel, channel), channel))
        {
            return;
        }

        Logger.LogWarning(
            "A Rabbit MQ delivery tag was rejected as unknown at {Uri}, which means the broker has already closed that channel. Proactively rebuilding the listener's channel so that in flight deliveries are not left racing its teardown. See GH-3950.",
            Address);

        // Deliberately not awaited: this runs from a settle path (a RetryBlock, or the dead letter
        // callback) and ReconnectedAsync takes _reconnectLock and does real broker work.
        _ = Task.Run(async () =>
        {
            try
            {
                await ReconnectedAsync();
            }
            catch (Exception e)
            {
                Logger.LogError(e,
                    "Error while proactively rebuilding the Rabbit MQ channel for {Uri} after a rejected delivery tag",
                    Address);
            }
        });
    }

    internal bool CanSettle(RabbitMqEnvelope envelope)
    {
        var channel = Channel;
        if (channel is null || !ReferenceEquals(channel, envelope.DeliveredOn) || !channel.IsOpen)
        {
            Logger.LogDebug(
                "Discarding an unsettleable Rabbit MQ delivery tag {DeliveryTag} at {Uri}; the channel it arrived on was closed or replaced. The broker will redeliver and the durable inbox will deduplicate.",
                envelope.DeliveryTag, Address);

            return false;
        }

        return true;
    }

    public ValueTask RequeueAsync(RabbitMqEnvelope envelope)
    {
        // N1. This nacked the original with requeue: false and THEN published the copy. A nack without requeue is
        // what sends a delivery through the queue's x-dead-letter-exchange, so on a queue with native dead
        // lettering (the default) every requeue dead lettered the original as well as putting a copy back -- and a
        // copy that could not be published left the message in the dead letter queue only. A requeue is a deferral
        // as far as the broker is concerned: publish the copy, then ACK the original, which never dead letters it.
        return envelope.DeferAsync();
    }

    /// <summary>
    /// GH-5123. Publish a deferred delivery's copy back to this queue, without settling the original. See
    /// <see cref="RabbitMqEnvelope.DeferAsync" /> for why the copy has to land before the original is acked.
    /// </summary>
    /// <remarks>
    /// GH-5781. The copy goes through the queue's confirmed sender, not the ordinary one. With publisher confirms off
    /// (the default) an ordinary publish returns once the frame is written, so a copy the broker refused, could not
    /// route, or never received because the sending connection dropped looked published, and the original was acked
    /// with no copy anywhere. This publish only returns once the broker has confirmed the copy, and throws otherwise,
    /// which leaves the original unacked for the caller's retry or for the broker to redeliver.
    /// </remarks>
    internal ValueTask PublishDeferredCopyAsync(RabbitMqEnvelope envelope)
    {
        // Resolved on every requeue rather than cached here, so a sender disposed underneath us is rebuilt (GH-3955)
        return Queue.ResolveConfirmedSender(_runtime).SendAsync(envelope);
    }

    public Task CompleteAsync(RabbitMqEnvelope envelope)
    {
        if (!CanSettle(envelope))
        {
            return Task.CompletedTask;
        }

        // GH-3706: multiple MUST stay false. `multiple: true` tells the broker "and every lower delivery
        // tag on this channel too", which is only correct when completions happen in delivery order.
        // They do not: out-of-order completion already happens today with ConsumerDispatchConcurrency
        // above 1. Acking tag N cumulatively swept up every lower unacked tag, including deliveries whose
        // handlers were still running -- and a crash at that moment is silent message loss.
        //
        // The GH-3492 attempt at this flip was reverted because it leaked a message into the quorum queues:
        // the cumulative sweep was covering for settle paths that never acknowledged a delivery on their
        // own. Those are settled at the source now -- WorkerQueueMessageConsumer's un-mappable-message
        // branch, which dead lettered and returned without touching the delivery at all, and
        // RabbitMqInteropFriendlyCallback.MoveToErrorsAsync, which posts a copy and leaves the settle to a
        // later CompleteAsync in another layer.
        //
        // Coalescing these into cumulative acks behind a batching window was measured and REJECTED:
        // basic.ack is a fire-and-forget frame, not an RPC, so batching saves no round trips while
        // the extra channel hops cost ~10% of max inline throughput. See the ledger in
        // RABBITMQ-PERF-DEEP-DIVE-PLAN.md.
        return envelope.DeliveredOn.BasicAckAsync(envelope.DeliveryTag, false, _cancellation).AsTask();
    }
}
