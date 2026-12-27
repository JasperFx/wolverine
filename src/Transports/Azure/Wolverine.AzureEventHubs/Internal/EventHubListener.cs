using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Processor;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Hands the events of the partitions this node owns to the receiver, and saves how far it got.
///
/// <para>Each partition is read in order, and different partitions at the same time. An event only counts as finished once
/// it is handled, or stored in the inbox, so a checkpoint never passes one that is queued or running.</para>
///
/// <para>A graceful stop has two phases. <see cref="StopAsync" /> hands over nothing more but keeps the partitions, so the
/// events that finish while the receiver drains still count. <see cref="DisposeAsync" /> saves the final checkpoints
/// while this node still owns the partitions, then lets go of them.</para>
/// </summary>
internal class EventHubListener : IListener, ISettlesAfterHandlingListener, IPausesForBackPressure,
    IReportConnectionState, ISupportDeadLetterQueue, IEventHubProcessorHandler
{
    /// <summary>
    /// How long a deferred event waits before the receiver gets it again, so one that keeps deferring cannot spin
    /// </summary>
    internal static readonly TimeSpan DeferralDelay = 1.Seconds();

    /// <summary>
    /// How long a failed message waits for another attempt when there was nowhere to put it. As in the durable receiver
    /// </summary>
    internal TimeSpan DeadLetterRedeliveryDelay { get; set; } = 30.Seconds();

    private readonly AzureEventHub _hub;
    private readonly IReceiver _receiver;
    private readonly ILogger _logger;
    private readonly TimeSpan _drainTimeout;
    private readonly DeadLetters? _deadLetters;
    private readonly EventHubProcessor _processor;
    private readonly EventHubCheckpointer _checkpointer;
    private readonly IIncomingMapper<EventData> _mapper;
    private readonly string? _messageTypeName;

    // Only the durable inbox deduplicates on the envelope id
    private readonly EventHubRecordIdentity? _identity;

    // Only the inbox gains from receiving events together: it stores them with one insert
    private readonly bool _receivesBatches;

    private readonly CancellationTokenSource _stopping = new();
    private readonly CancellationToken _stoppingToken;

    // Completes once a stop was requested and the last hand over to the receiver returned
    private readonly TaskCompletionSource _idle = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object _handingOverLock = new();
    private int _handingOver;
    private bool _stopRequested;
    private int _disposed;

    // Set while back pressure pauses this listener, and completed when it resumes
    private volatile TaskCompletionSource? _paused;

    internal EventHubListener(AzureEventHub hub, IIncomingMapper<EventData> mapper, IReceiver receiver, ILogger logger,
        TimeSpan drainTimeout, TimeProvider? clock = null, DeadLetters? deadLetters = null)
    {
        _hub = hub;
        _mapper = mapper;
        _receiver = receiver;
        _logger = logger;
        _drainTimeout = drainTimeout;
        _deadLetters = deadLetters;
        _stoppingToken = _stopping.Token;
        _messageTypeName = hub.MessageType?.ToMessageTypeName();
        Address = hub.Uri;

        Problems = new EventHubProblems(clock ?? TimeProvider.System);

        var isDurable = hub.Mode == EndpointMode.Durable;
        _receivesBatches = isDurable;
        _identity = isDurable
            ? new EventHubRecordIdentity(hub.Parent.Protocol, hub.HubName, hub.EffectiveConsumerGroup)
            : null;

        var store = hub.Parent.RequireCheckpointStore(hub.Uri);
        _processor = hub.Parent.CreateProcessor(hub, store);
        _processor.Handler = this;
        _checkpointer = new EventHubCheckpointer(store,
            new EventHubSubscription(_processor.FullyQualifiedNamespace, hub.HubName, hub.EffectiveConsumerGroup),
            _processor.Identifier, hub.CheckpointMode, hub.CheckpointBatchCount, hub.CheckpointInterval, logger, Problems);
    }

    public Uri Address { get; }

    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    // A retry stored in the inbox replaces this delivery, which is then finished
    public bool RequiresAckAfterPersistedRetry => true;

    internal EventHubCheckpointer Checkpointer => _checkpointer;

    internal string HubName => _hub.HubName;
    internal EventHubProblems Problems { get; }
    EventHubProblems IEventHubProcessorHandler.Problems => Problems;

    // A stop is deliberate, and this listener is about to be disposed
    internal bool IsRunning => _processor.IsRunning || _stoppingToken.IsCancellationRequested;
    internal IEnumerable<string> OwnedPartitions => _checkpointer.PartitionIds;

    public TransportConnectionState ConnectionState => IsRunning
        ? Problems.ConnectionState
        : TransportConnectionState.Disconnected;

    internal async Task StartAsync(CancellationToken token)
    {
        try
        {
            if (_hub.StartingPosition == EventPosition.Latest)
            {
                // A producer, because it can read a partition's end over the same credentials as everything else. It
                // connects the way the processor will
                await using var client = _hub.Parent.CreateProducer(_hub.HubName, _hub.Parent.ListenerClientOptions());
                await _checkpointer.ReadStartingPositionsAsync(client, token);
            }

            await _processor.StartProcessingAsync(token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            // The SDK checks the hub and the checkpoint store together and wraps whatever it finds
            var cause = e is AggregateException { InnerExceptions.Count: 1 } ? e.InnerException! : e;
            throw new InvalidOperationException(
                $"Could not start listening to event hub '{_hub.HubName}' with consumer group '{_hub.EffectiveConsumerGroup}'. Check that the hub and the checkpoint container both exist and that the credentials may read the hub and write to the container: {cause.Message}",
                cause);
        }

        _checkpointer.Start();
        _hub.Parent.Register(this);

        // Named here because Azure accepts a consumer group that was never created, so a typing mistake raises no error
        _logger.LogInformation("Listening to event hub {HubName} with consumer group {ConsumerGroup}", _hub.HubName,
            _hub.EffectiveConsumerGroup);
    }

    async Task IEventHubProcessorHandler.PartitionAssignedAsync(string partitionId, CancellationToken token)
    {
        _logger.LogDebug("Partition {PartitionId} was assigned to the listener at {Uri}", partitionId, Address);

        // This node owns the partition now, and the SDK looks up its checkpoint right after this returns
        await _checkpointer.SaveStartingPositionIfMissingAsync(partitionId, token);
        _checkpointer.PartitionAssigned(partitionId);
    }

    void IEventHubProcessorHandler.PartitionLost(string partitionId, ProcessingStoppedReason reason)
    {
        _logger.LogDebug("Partition {PartitionId} left the listener at {Uri}: {Reason}", partitionId, Address, reason);
        _checkpointer.PartitionLost(partitionId);
    }

    void IEventHubProcessorHandler.Failed(Exception exception, string? partitionId, string operation)
    {
        // Without a partition, the processor has recorded it already
        if (partitionId != null) Problems.Failed(EventHubActivity.Receive, partitionId, exception);

        _logger.LogError(exception, "Error in the event processor for {Uri}, partition {PartitionId}, while {Operation}",
            Address, partitionId ?? "(none)", operation);
    }

    async Task IEventHubProcessorHandler.ProcessAsync(IReadOnlyList<EventData> events, string partitionId,
        CancellationToken token)
    {
        // Also called without any events, now and then, on a partition that has none
        Problems.Succeeded(EventHubActivity.Receive, partitionId);

        try
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _stoppingToken);

            // The assignment these events were read under, even if the partition is lost and comes back meanwhile
            var progress = _checkpointer.ProgressFor(partitionId);
            if (progress != null)
            {
                await handOverAsync(events, progress, linked.Token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested || _stoppingToken.IsCancellationRequested)
        {
            // What was not handed over was never tracked, so no checkpoint passes it
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error receiving events from partition {PartitionId} at {Uri}", partitionId, Address);
        }

        if (_stoppingToken.IsCancellationRequested)
        {
            // Returning would make the SDK read on. Hold the partition instead until the dispose lets go of it
            await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task handOverAsync(IReadOnlyList<EventData> events, PartitionProgress progress, CancellationToken token)
    {
        if (_receivesBatches)
        {
            await waitWhilePausedAsync(token);
            await handOverAsync(progress, events);
            return;
        }

        foreach (var data in events)
        {
            await waitWhilePausedAsync(token);
            token.ThrowIfCancellationRequested();
            await handOverAsync(progress, [data]);
        }
    }

    private async Task handOverAsync(PartitionProgress progress, IReadOnlyList<EventData> events)
    {
        if (!tryBeginHandingOver()) return;

        try
        {
            var envelopes = new List<EventHubEnvelope>(events.Count);
            foreach (var data in events)
            {
                if (await tryBuildAsync(progress, data) is { } envelope) envelopes.Add(envelope);
            }

            if (envelopes.Count == 0) return;

            try
            {
                if (envelopes.Count == 1)
                {
                    await _receiver.ReceivedAsync(this, envelopes[0]);
                }
                else
                {
                    await _receiver.ReceivedAsync(this, envelopes.ToArray<Envelope>());
                }
            }
            catch (OperationCanceledException)
            {
                // The application is shutting down. Left unfinished, the events are read again later
                throw;
            }
            catch (Exception e)
            {
                _logger.LogError(e, "The receiver for {Uri} rejected {Count} event(s), which are skipped", Address,
                    envelopes.Count);
                foreach (var envelope in envelopes) await _checkpointer.FinishAsync(envelope.Delivery);
            }
        }
        finally
        {
            endHandingOver();
        }
    }

    // Null for an event that cannot be read, which is finished right away so that it does not hold up its partition
    private async ValueTask<EventHubEnvelope?> tryBuildAsync(PartitionProgress progress, EventData data)
    {
        var delivery = progress.Track(data);
        try
        {
            var envelope = new EventHubEnvelope(delivery) { Id = Guid.Empty };
            _mapper.MapIncomingToEnvelope(envelope, data);

            if (envelope.Id == Guid.Empty)
            {
                envelope.Id = _identity?.IdFor(progress.PartitionId, data.SequenceNumber, data.EnqueuedTime) ?? Envelope.IdGenerator();
            }

            envelope.MessageType ??= _messageTypeName;
            envelope.PartitionKey ??= EventHubInterop.KeyOf(data);
            if (_hub.GroupByKey) envelope.GroupId = envelope.PartitionKey;
            return envelope;
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "Event {SequenceNumber} in partition {PartitionId} of {Uri} cannot be mapped to an envelope and is skipped",
                data.SequenceNumber, progress.PartitionId, Address);
            await _checkpointer.FinishAsync(delivery);
            return null;
        }
    }

    public ValueTask CompleteAsync(Envelope envelope)
    {
        return envelope is EventHubEnvelope e ? _checkpointer.FinishAsync(e.Delivery) : ValueTask.CompletedTask;
    }

    /// <summary>
    /// Event Hubs cannot take an event back, so the receiver gets it again after a pause. Once this listener stops, or
    /// loses the event's partition, the event is left alone: no checkpoint has passed it, so whoever reads the partition
    /// next gets it
    /// </summary>
    public ValueTask DeferAsync(Envelope envelope) => deferAsync(envelope, DeferralDelay);

    private ValueTask deferAsync(Envelope envelope, TimeSpan delay)
    {
        // On a task of its own. A receiver that defers whatever it gets would otherwise recurse until the stack ran out
        if (!_stoppingToken.IsCancellationRequested && !wasReadUnderALostAssignment(envelope))
        {
            _ = Task.Run(() => redeliverAsync(envelope, delay), CancellationToken.None);
        }

        return ValueTask.CompletedTask;
    }

    // The partition's next owner reads the event again, so handling this copy as well would only repeat it
    private static bool wasReadUnderALostAssignment(Envelope envelope)
    {
        return envelope is EventHubEnvelope { Delivery.Progress.IsReleased: true };
    }

    private async Task redeliverAsync(Envelope envelope, TimeSpan delay)
    {
        try
        {
            await Task.Delay(delay, _stoppingToken);
            await waitWhilePausedAsync(_stoppingToken);
            if (wasReadUnderALostAssignment(envelope)) return;
            if (!tryBeginHandingOver()) return;

            try
            {
                await _receiver.ReceivedAsync(this, envelope);
            }
            finally
            {
                endHandingOver();
            }
        }
        catch (OperationCanceledException)
        {
            // Stopping
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error redelivering deferred envelope {EnvelopeId} at {Uri}", envelope.Id, Address);
        }
    }

    bool ISupportDeadLetterQueue.NativeDeadLetterQueueEnabled => _deadLetters != null;

    /// <summary>
    /// For inline and buffered listeners. The caller finishes the event once this returns. When the message could not be
    /// stored anywhere, this throws instead and the event stays unfinished, so neither a retry nor a restart loses it
    /// </summary>
    async Task ISupportDeadLetterQueue.MoveToErrorsAsync(Envelope envelope, Exception exception)
    {
        try
        {
            await _deadLetters!.MoveAsync(envelope, exception, _logger);
        }
        catch (Exception e)
        {
            await deferAsync(envelope, DeadLetterRedeliveryDelay);
            throw new DeadLetterMoveFailedException(
                $"Envelope {envelope.Id} from {Address} could not be dead lettered. It is tried again in {DeadLetterRedeliveryDelay}, or when its partition is next read",
                e);
        }
    }

    // A buffered listener's events are unfinished until they are handled, so closing the processor would have another
    // node repeat them. A durable listener's are in the inbox already and it can stop as usual
    bool IPausesForBackPressure.PausesForBackPressure => _hub.Mode == EndpointMode.BufferedInMemory;

    ValueTask IPausesForBackPressure.PauseForBackPressureAsync()
    {
        _paused ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return ValueTask.CompletedTask;
    }

    ValueTask IPausesForBackPressure.ResumeAfterBackPressureAsync()
    {
        var paused = _paused;
        _paused = null;
        paused?.TrySetResult();
        return ValueTask.CompletedTask;
    }

    private async ValueTask waitWhilePausedAsync(CancellationToken token)
    {
        while (_paused is { } paused) await paused.Task.WaitAsync(token);
    }

    private bool tryBeginHandingOver()
    {
        lock (_handingOverLock)
        {
            if (_stopRequested) return false;
            _handingOver++;
            return true;
        }
    }

    private void endHandingOver()
    {
        lock (_handingOverLock)
        {
            if (--_handingOver == 0 && _stopRequested) _idle.TrySetResult();
        }
    }

    public async ValueTask StopAsync()
    {
        lock (_handingOverLock)
        {
            _stopRequested = true;
            if (_handingOver == 0) _idle.TrySetResult();
        }

        await _stopping.CancelAsync();
        await withinDrainTimeoutAsync(_idle.Task, "finish handing over events");
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        _hub.Parent.Unregister(this);

        // A stop that ran out of time is not waited for again. The checkpoints come first: whoever is stopping this
        // listener may not wait much longer either
        if (!_stoppingToken.IsCancellationRequested) await StopAsync();
        await withinDrainTimeoutAsync(_checkpointer.SaveAllAsync(), "save its checkpoints");

        var stopping = withinDrainTimeoutAsync(_processor.StopProcessingAsync(CancellationToken.None), "stop its processor");

        // The processor cannot stop before a handler that is still running on one of its partitions
        if (_idle.Task.IsCompleted) await stopping;
        await _checkpointer.DisposeAsync();

        // _stopping is not disposed: a processor that would not stop, or a late deferral, may still use its token
    }

    // Shutdown goes on whatever happens. Anything left unsaved is delivered again
    private async Task withinDrainTimeoutAsync(Task task, string description)
    {
        try
        {
            await task.WaitAsync(_drainTimeout);
        }
        catch (TimeoutException)
        {
            _logger.LogWarning("The listener at {Uri} did not {Description} within the drain timeout of {DrainTimeout}",
                Address, description, _drainTimeout);
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "The listener at {Uri} failed to {Description}", Address, description);
        }
    }
}
