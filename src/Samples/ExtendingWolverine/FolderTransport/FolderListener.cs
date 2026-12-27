using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace FolderTransport;

#region sample_folder_listener_receiving

public class FolderListener : IListener, IReportReceiveLoopHealth,
    ISupportDeadLetterQueue, ISupportNativeScheduling, ISupportLeaseRenewal
{
    private readonly FolderEndpoint _endpoint;
    private readonly FolderQueue _queue;
    private readonly IReceiver _receiver;
    private readonly ILogger _logger;
    private readonly DurabilitySettings _settings;
    private readonly TimeProvider _clock;
    private readonly BackgroundReceiveLoop _loop;

    public FolderListener(FolderEndpoint endpoint, IWolverineRuntime runtime, IReceiver receiver)
    {
        _endpoint = endpoint;
        _queue = endpoint.Queue;
        _receiver = receiver;
        _settings = runtime.DurabilitySettings;

        // The application's clock, always registered. "Due" has to be decided on the clock that computed the due time
        _clock = runtime.Services.GetRequiredService<TimeProvider>();

        _logger = runtime.LoggerFactory.CreateLogger<FolderListener>();

        // Wolverine's own polling loop: back-off after errors, idle delay, heartbeat and clean shut down
        _loop = new BackgroundReceiveLoop(endpoint.Uri, _logger, tryReceiveAsync, runtime.Cancellation,
            IdleDelays.For(endpoint));
        _loop.Start();
    }

    public Uri Address => _endpoint.Uri;
    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    // One pass of the loop. Returning false means "found nothing", and the loop waits before the next pass
    private async Task<bool> tryReceiveAsync(CancellationToken token)
    {
        _queue.ReleaseExpiredLeases(_endpoint.LeaseDuration);

        // An inline endpoint handles a batch one message at a time, inside the call to ReceivedAsync() below. Take only
        // one then, rather than sit on messages another node could be working on
        var maximum = _endpoint.Mode == EndpointMode.Inline ? 1 : _endpoint.MessageBatchSize;

        var deliveries = await _queue.ReceiveAsync(maximum, _clock.GetUtcNow(), token);
        if (deliveries.Count == 0) return false;

        var envelopes = new List<Envelope>(deliveries.Count);
        foreach (var delivery in deliveries)
        {
            var envelope = new FolderEnvelope(delivery.Receipt);
            try
            {
                EnvelopeSerializer.ReadEnvelopeData(envelope, delivery.Body);
                envelopes.Add(envelope);
            }
            catch (Exception e)
            {
                // Not even an envelope. No error policy can see it, so it is up to the listener to get it out of the way
                _logger.LogError(e, "Unreadable message in {Queue}, moving it to the dead letters", Address);
                _queue.Reject(delivery.Receipt);
            }
        }

        // Hand over to Wolverine. When this returns depends on the endpoint's mode, but it is always safe to ask for more
        await _receiver.ReceivedAsync(this, envelopes.ToArray());

        return true;
    }

    // Stop receiving, but stay able to settle whatever is still being handled
    public async ValueTask StopAsync() => await _loop.StopAsync(_settings.DrainTimeout);

    public ValueTask DisposeAsync() => _loop.DisposeAsync();

    // Lets health checks tell a quiet queue from a dead loop
    public ReceiveLoopStatus ReceiveLoopStatus => _loop.ReceiveLoopStatus;
    public DateTimeOffset? LastReceiveLoopActivityAt => _loop.LastReceiveLoopActivityAt;

    #endregion

    #region sample_folder_listener_settling

    // The message is done with: "ack"
    public ValueTask CompleteAsync(Envelope envelope)
    {
        if (envelope is FolderEnvelope e) _queue.Acknowledge(e.Receipt);
        return ValueTask.CompletedTask;
    }

    // Not handled, make it available again: "nack". Publish first and acknowledge second, so that a crash in between
    // leaves two copies instead of none
    public async ValueTask DeferAsync(Envelope envelope)
    {
        await republishAsync(envelope, _clock.GetUtcNow());
    }

    public async Task<bool> TryRequeueAsync(Envelope envelope)
    {
        await DeferAsync(envelope);
        return true;
    }

    // Serialized again, rather than renamed back, because the envelope has changed since: Attempts, for one
    private async Task republishAsync(Envelope envelope, DateTimeOffset due)
    {
        await _queue.PublishAsync(envelope.Id, EnvelopeSerializer.Serialize(envelope), due);
        await CompleteAsync(envelope);
    }

    #endregion

    #region sample_folder_listener_capabilities

    // ISupportDeadLetterQueue: without it, or when it is not enabled, dead letters go to the message store
    public bool NativeDeadLetterQueueEnabled => _endpoint.DeadLetterQueueEnabled;

    public async Task MoveToErrorsAsync(Envelope envelope, Exception exception)
    {
        // The standard exception-type, exception-message, failed-at... headers
        DeadLetterQueueConstants.StampFailureMetadata(envelope, exception);

        await _queue.PublishErrorAsync(envelope.Id, EnvelopeSerializer.Serialize(envelope),
            _clock.GetUtcNow());
        await CompleteAsync(envelope);
    }

    // ISupportNativeScheduling: used by the ScheduleRetry() error policies, and by ReScheduleAsync() in a handler.
    // Not for a durable endpoint! Its inbox already knows this message id, so the copy published below would be
    // discarded as a duplicate. The inbox schedules the retry instead
    public bool NativeSchedulingEnabled => _endpoint.Mode != EndpointMode.Durable;

    public async Task MoveToScheduledUntilAsync(Envelope envelope, DateTimeOffset time)
    {
        envelope.ScheduledTime = time;
        await republishAsync(envelope, time);
    }

    // ISupportLeaseRenewal: in NativeAck mode Wolverine calls this for as long as messages wait or are being handled
    public TimeSpan LeaseDuration => _endpoint.LeaseDuration;
    public TimeSpan MaximumLeaseExtension => TimeSpan.FromHours(12);

    public ValueTask<IReadOnlyList<Envelope>> RenewLeasesAsync(IReadOnlyList<Envelope> envelopes,
        CancellationToken token)
    {
        // Report the ones that were lost
        IReadOnlyList<Envelope> lost = envelopes.OfType<FolderEnvelope>()
            .Where(x => !_queue.TryRenewLease(x.Receipt)).ToArray();

        return ValueTask.FromResult(lost);
    }

    #endregion
}
