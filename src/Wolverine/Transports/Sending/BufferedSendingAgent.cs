using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Logging;
using Wolverine.Runtime;

namespace Wolverine.Transports.Sending;

internal class BufferedSendingAgent : SendingAgent, IDrainsAtShutdown
{
    // Failed batches are set aside from the sender's callbacks, which run concurrently when the endpoint sends batches in
    // parallel, and taken back out by a replay on another thread
    private readonly object _queueLock = new();
    private List<Envelope> _queued = new();

    // GH-7004. Envelopes dropped from what is set aside, past Endpoint.MaximumEnvelopeRetryStorage, since the last
    // replay. Guarded by _queueLock
    private int _droppedSinceReplay;

    private readonly ILogger _logger;
    private readonly IWolverineRuntime? _runtime;
    private Counter<int>? _droppedCounter;

    public BufferedSendingAgent(ILogger logger, IMessageTracker messageLogger, ISender sender,
        DurabilitySettings settings, Endpoint endpoint) : base(logger, messageLogger, sender, settings, endpoint)
    {
        _logger = logger;
    }

    public BufferedSendingAgent(ILogger logger, IMessageTracker messageLogger, ISender sender,
        DurabilitySettings settings, Endpoint endpoint, IWolverineRuntime? runtime,
        SendingFailurePolicies? sendingFailurePolicies) : base(logger, messageLogger, sender, settings, endpoint, runtime, sendingFailurePolicies)
    {
        _logger = logger;
        _runtime = runtime;
    }

    public override bool IsDurable => false;

    bool IDrainsAtShutdown.IsSending => IsSending;

    bool IDrainsAtShutdown.HoldsMessages
    {
        get
        {
            lock (_queueLock)
            {
                if (_queued.Any(x => ShutdownDrain.IsWorthKeeping(x, _settings))) return true;
            }

            return scheduledRetries.Waiting.Any(x => ShutdownDrain.IsWorthKeeping(x, _settings)) || IsSending;
        }
    }

    bool IDrainsAtShutdown.TryResumeForLastAttempt() => TryResumeForLastAttempt();

    bool IDrainsAtShutdown.HasGivenUp { get; set; }

    void IDrainsAtShutdown.FlushBatches() => ShutdownDrain.FlushBatches(_sender);

    void IDrainsAtShutdown.WarnAboutUnsentMessages()
    {
        Envelope[] held;
        lock (_queueLock)
        {
            held = _queued.Concat(scheduledRetries.Waiting)
                .Where(x => !x.IsExpired() && !ShutdownDrain.IsWolverinesOwn(x)).ToArray();
        }

        var unsent = QueueDepth;
        _warnedAboutUnsent = held.Length + unsent > 0;

        ShutdownDrain.LogUnsent(_logger, Destination, held.Length + unsent, held.Length,
            [..held, ..unsent > 0 ? ShutdownDrain.UnsentInBatches(_sender) : []]);
    }

    public override Task EnqueueForRetryAsync(OutgoingMessageBatch batch)
    {
        var dropped = 0;
        var firstDropOfOutage = false;

        lock (_queueLock)
        {
            _queued.AddRange(batch.Messages);
            _queued.RemoveAll(e => e.IsExpired());

            if (_queued.Count > Endpoint.MaximumEnvelopeRetryStorage)
            {
                dropped = _queued.Count - Endpoint.MaximumEnvelopeRetryStorage;
                _queued.RemoveRange(0, dropped);

                firstDropOfOutage = _droppedSinceReplay == 0;
                _droppedSinceReplay += dropped;
            }
        }

        if (dropped > 0) recordDropped(dropped, firstDropOfOutage);

        return Task.CompletedTask;
    }

    // GH-7004. Every drop is counted, but only the first of an outage is logged here: a long outage sets aside a failed
    // batch over and over, and a warning for each would bury everything else in the log. The total is logged when what
    // is left is replayed
    private void recordDropped(int dropped, bool firstDropOfOutage)
    {
        if (_runtime?.Meter is { } meter)
        {
            _droppedCounter ??= meter.CreateCounter<int>(MetricsConstants.SendingEnvelopesDropped,
                MetricsConstants.Messages,
                "Number of envelopes a buffered sending agent dropped from what it set aside for retry while its circuit was open, past the endpoint's MaximumEnvelopeRetryStorage");

            if (_droppedCounter.Enabled)
            {
                var tags = new TagList { { MetricsConstants.MessageDestinationKey, Endpoint.Uri.ToString() } };
                if (_runtime.Options?.ServiceName is { } serviceName) tags.Add(MetricsConstants.SourceKey, serviceName);
                _droppedCounter.Add(dropped, tags);
            }
        }

        if (firstDropOfOutage)
        {
            _logger.LogWarning(
                "Dropped the {Count} oldest message(s) set aside for retry to {Endpoint} because more than {Maximum} (the endpoint's MaximumEnvelopeRetryStorage) are waiting for its sending circuit to close. Any further drops are counted in the {Metric} metric and reported when sending resumes",
                dropped, Endpoint.Uri, Endpoint.MaximumEnvelopeRetryStorage, MetricsConstants.SendingEnvelopesDropped);
        }
    }

    protected override async Task afterRestartingAsync(ISender sender)
    {
        List<Envelope> queued;
        int dropped;
        lock (_queueLock)
        {
            queued = _queued;
            _queued = new();
            dropped = _droppedSinceReplay;
            _droppedSinceReplay = 0;
        }

        if (dropped > 0)
        {
            _logger.LogWarning(
                "Resending {Count} message(s) set aside for retry to {Endpoint}. {Dropped} older message(s) were dropped while its sending circuit was open, because more than {Maximum} (the endpoint's MaximumEnvelopeRetryStorage) were waiting",
                queued.Count, Endpoint.Uri, dropped, Endpoint.MaximumEnvelopeRetryStorage);
        }

        for (var i = 0; i < queued.Count; i++)
        {
            var envelope = queued[i];
            if (!envelope.IsExpired())
            {
                await postToSendingAsync(envelope);
            }
        }
    }

    public override Task MarkSuccessfulAsync(OutgoingMessageBatch outgoing)
    {
        return MarkSuccessAsync();
    }

    public override Task MarkSuccessfulAsync(Envelope outgoing)
    {
        return MarkSuccessAsync();
    }

    protected override async Task storeAndForwardAsync(Envelope envelope)
    {
        // GH-7003. A latched agent (its circuit is open, or a PauseSending rule paused it) holds a new send as
        // Envelope.QuickSendAsync does: set aside behind what is already waiting, under the same
        // MaximumEnvelopeRetryStorage cap, and sent when the agent resumes. It used to go straight to the sender
        if (Latched)
        {
            await holdWhileLatchedAsync(envelope);
            return;
        }

        using var activity = Endpoint.TelemetryEnabled ? WolverineTracing.StartSending(envelope) : null;
        try
        {
            await postToSendingAsync(envelope);
        }
        finally
        {
            activity?.Stop();
        }
    }
}