using System.Diagnostics.Metrics;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Logging;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Transports.Sending;

/// <summary>
///     Follow-ups to <see cref="set_aside_sends_are_replayed_when_the_circuit_closes" /> (GH-6991): new traffic closing
///     the circuit of a buffered agent, a replay racing the shutdown, and what a buffered agent drops past
///     <see cref="Wolverine.Configuration.Endpoint.MaximumEnvelopeRetryStorage" /> (GH-7004)
/// </summary>
public class set_aside_sends_follow_ups : IAsyncDisposable
{
    // Long enough that the circuit watcher never pings during a test
    private readonly LocalQueue theEndpoint = new("set-aside-follow-ups")
    {
        PingIntervalForCircuitResume = 1.Hours(),
        MessageBatchSize = 1
    };

    private readonly DurabilitySettings theSettings = new();
    private readonly RecordingLogger theLogger = new();
    private readonly List<IAsyncDisposable> _disposables = [];

    public async ValueTask DisposeAsync()
    {
        foreach (var disposable in _disposables) await disposable.DisposeAsync();
    }

    private T agentFor<T>(ISenderProtocol protocol, Func<ISender, T> build) where T : SendingAgent
    {
        var sender = new BatchedSender(theEndpoint, protocol, CancellationToken.None, NullLogger.Instance);
        var agent = build(sender);
        sender.RegisterCallback(agent);
        _disposables.Add(agent);
        return agent;
    }

    private BufferedSendingAgent bufferedAgentFor(ISenderProtocol protocol, IWolverineRuntime? runtime = null) =>
        agentFor(protocol, sender => new BufferedSendingAgent(theLogger, Substitute.For<IMessageTracker>(), sender,
            theSettings, theEndpoint, runtime, null));

    // Latched as a failure that opens the circuit leaves the agent, with these set aside for retry
    private async Task<Envelope[]> latchWithSetAsideAsync(SendingAgent agent, int count, int perBatch = 1)
    {
        await agent.LatchAndDrainAsync();

        // Latching logs the broken circuit as an error. Each test is about what comes after it
        theLogger.Clear();

        var envelopes = Enumerable.Range(0, count).Select(_ => ObjectMother.Envelope()).ToArray();
        foreach (var batch in envelopes.Chunk(perBatch))
        {
            await agent.EnqueueForRetryAsync(new OutgoingMessageBatch(theEndpoint.Uri, batch));
        }

        return envelopes;
    }

    private static async Task waitUntilAsync(Func<bool> condition, string description)
    {
        var deadline = DateTime.UtcNow.Add(5.Seconds());
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting until {description}");
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }
    }

    private static async Task assertEachSentOnceAsync(StubProtocol protocol, IReadOnlyCollection<Envelope> envelopes)
    {
        await waitUntilAsync(() => protocol.SentIds.Length >= envelopes.Count,
            $"{envelopes.Count} envelopes are sent, {protocol.SentIds.Length} were at first");

        // Long enough for a second send of any of them to show up
        await Task.Delay(100, TestContext.Current.CancellationToken);
        protocol.SentIds.ShouldBe(envelopes.Select(x => x.Id), ignoreOrder: true);
    }

    /// <summary>
    ///     New traffic does not check the latch, so a <see cref="SendingAgent.StoreAndForwardAsync" /> that gets through
    ///     closes the circuit, and what was set aside has to go out with it, once
    /// </summary>
    [Fact]
    public async Task a_new_send_that_gets_through_while_latched_replays_what_was_set_aside_once()
    {
        var protocol = new StubProtocol();
        protocol.Open();
        var agent = bufferedAgentFor(protocol);

        var setAside = await latchWithSetAsideAsync(agent, 5);
        agent.Latched.ShouldBeTrue();
        protocol.SentIds.ShouldBeEmpty();

        var fresh = ObjectMother.Envelope();
        await agent.StoreAndForwardAsync(fresh);

        await assertEachSentOnceAsync(protocol, [fresh, .. setAside]);
        agent.Latched.ShouldBeFalse();

        // A later send has nothing left to replay
        var later = ObjectMother.Envelope();
        await agent.StoreAndForwardAsync(later);
        await assertEachSentOnceAsync(protocol, [fresh, .. setAside, later]);
    }

    /// <summary>
    ///     A replay that the shutdown races fails sending through a sender that is going away. That is the shutdown,
    ///     not an "Unexpected failure", and it must not be retried forever
    /// </summary>
    [Fact]
    public async Task a_replay_that_fails_because_the_runtime_is_stopping_ends_quietly()
    {
        var protocol = new StubProtocol();
        protocol.Open();
        var agent = agentFor(protocol, sender => new GatedReplayAgent(theLogger, sender, theSettings, theEndpoint));
        await latchWithSetAsideAsync(agent, 3);

        var resuming = agent.ResumeSendingAsync();
        await agent.ReplayReached.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);

        theSettings.Cancel();
        agent.ReleaseReplay();

        await resuming.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);
        agent.ReplayAttempts.ShouldBe(1);
        theLogger.Entries.ShouldNotContain(x => x.Level >= LogLevel.Error);
    }

    [Fact]
    public async Task nothing_is_replayed_once_the_runtime_is_stopping()
    {
        var protocol = new StubProtocol();
        protocol.Open();
        var agent = bufferedAgentFor(protocol);
        await latchWithSetAsideAsync(agent, 3);

        theSettings.Cancel();
        await agent.ResumeSendingAsync();

        await Task.Delay(100, TestContext.Current.CancellationToken);
        protocol.SentIds.ShouldBeEmpty();
        theLogger.Entries.ShouldNotContain(x => x.Level >= LogLevel.Error);
    }

    /// <summary>
    ///     GH-7004. A buffered agent keeps at most MaximumEnvelopeRetryStorage set aside and drops the oldest past it.
    ///     It used to do so without a word
    /// </summary>
    [Fact]
    public async Task envelopes_dropped_past_the_retry_storage_are_logged_once_and_metered()
    {
        theEndpoint.MaximumEnvelopeRetryStorage = 5;

        using var meter = new Meter(MetricsConstants.MeterName);
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Meter.Returns(meter);
        runtime.Options.Returns(new WolverineOptions { ServiceName = "drops" });

        var measurements = new List<(int Value, Dictionary<string, object?> Tags)>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (ReferenceEquals(instrument.Meter, meter) && instrument.Name == MetricsConstants.SendingEnvelopesDropped)
            {
                l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<int>((_, value, tags, _) =>
        {
            lock (measurements) measurements.Add((value, tags.ToArray().ToDictionary(x => x.Key, x => x.Value)));
        });
        listener.Start();

        var protocol = new StubProtocol();
        protocol.Open();
        var agent = bufferedAgentFor(protocol, runtime);

        // Three failed batches of four: the second drops three and the third four, oldest first
        var setAside = await latchWithSetAsideAsync(agent, 12, perBatch: 4);

        measurements.Select(x => x.Value).ShouldBe([3, 4]);
        foreach (var (_, tags) in measurements)
        {
            tags[MetricsConstants.MessageDestinationKey].ShouldBe(theEndpoint.Uri.ToString());
            tags[MetricsConstants.SourceKey].ShouldBe("drops");
        }

        // One warning for the outage, not one per drop
        var warning = theLogger.Entries.ShouldHaveSingleItem();
        warning.Level.ShouldBe(LogLevel.Warning);
        warning.Message.ShouldContain("3 oldest");
        warning.Message.ShouldContain(theEndpoint.Uri.ToString());

        await agent.ResumeSendingAsync();

        // Only the newest five are left to send, and the replay reports everything dropped while the circuit was open
        await assertEachSentOnceAsync(protocol, setAside.Skip(7).ToArray());
        var warnings = theLogger.Entries.Where(x => x.Level == LogLevel.Warning).ToArray();
        warnings.Length.ShouldBe(2);
        warnings[1].Message.ShouldContain("7 older message(s) were dropped");
        warnings[1].Message.ShouldContain(theEndpoint.Uri.ToString());

        // A later outage starts its own count, with its own first warning
        await latchWithSetAsideAsync(agent, 6, perBatch: 6);
        measurements.Select(x => x.Value).ShouldBe([3, 4, 1]);
        theLogger.Entries.ShouldHaveSingleItem().Message.ShouldContain("1 oldest");
    }

    [Fact]
    public async Task nothing_is_logged_or_metered_while_under_the_retry_storage()
    {
        using var meter = new Meter(MetricsConstants.MeterName);
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Meter.Returns(meter);

        var protocol = new StubProtocol();
        protocol.Open();
        var agent = bufferedAgentFor(protocol, runtime);

        var setAside = await latchWithSetAsideAsync(agent, theEndpoint.MaximumEnvelopeRetryStorage);
        await agent.ResumeSendingAsync();

        await assertEachSentOnceAsync(protocol, setAside);
        theLogger.Entries.ShouldNotContain(x => x.Level >= LogLevel.Warning);
    }

    private class GatedReplayAgent(ILogger logger, ISender sender, DurabilitySettings settings, LocalQueue endpoint)
        : BufferedSendingAgent(logger, Substitute.For<IMessageTracker>(), sender, settings, endpoint)
    {
        private readonly TaskCompletionSource _reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _attempts;

        public Task ReplayReached => _reached.Task;
        public int ReplayAttempts => Volatile.Read(ref _attempts);
        public void ReleaseReplay() => _released.TrySetResult();

        protected override async Task afterRestartingAsync(ISender sender)
        {
            Interlocked.Increment(ref _attempts);
            _reached.TrySetResult();
            await _released.Task;

            // What a sender handed the runtime's cancellation, or one already torn down, throws in the middle of a
            // shutdown
            throw new OperationCanceledException("The application is shutting down");
        }
    }

    private class StubProtocol : ISenderProtocol
    {
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Guid> _sent = [];

        public Guid[] SentIds
        {
            get
            {
                lock (_sent) return _sent.ToArray();
            }
        }

        public void Open() => _open.TrySetResult();

        public async Task SendBatchAsync(ISenderCallback callback, OutgoingMessageBatch batch)
        {
            await _open.Task;
            lock (_sent) _sent.AddRange(batch.Messages.Where(x => !x.IsPing()).Select(x => x.Id));
            await callback.MarkSuccessfulAsync(batch);
        }
    }

    private record LogEntry(LogLevel Level, string Message);

    private class RecordingLogger : ILogger
    {
        private readonly List<LogEntry> _entries = [];

        public LogEntry[] Entries
        {
            get
            {
                lock (_entries) return _entries.ToArray();
            }
        }

        public void Clear()
        {
            lock (_entries) _entries.Clear();
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        // Debug and up, so a test sees what an agent logs and not the trace of every batch
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            lock (_entries) _entries.Add(new LogEntry(logLevel, formatter(state, exception)));
        }
    }
}
