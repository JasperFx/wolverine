using JasperFx.Blocks;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.ErrorHandling.Matches;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Partitioning;
using Wolverine.Transports;

namespace Wolverine.ErrorHandling;

internal class CircuitBreakerTrackedExecutorFactory : IExecutorFactory
{
    private readonly IExecutorFactory _innerFactory;

    public CircuitBreakerTrackedExecutorFactory(CircuitBreaker breaker, IExecutorFactory innerFactory)
    {
        Breaker = breaker;
        _innerFactory = innerFactory;
    }

    public CircuitBreaker Breaker { get; }

    public IExecutor BuildFor(Type messageType)
    {
        var executor = _innerFactory.BuildFor(messageType);
        if (executor is Executor e)
        {
            return e.WrapWithMessageTracking(Breaker);
        }

        return executor;
    }

    public IExecutor BuildFor(Type messageType, Endpoint endpoint)
    {
        var executor = _innerFactory.BuildFor(messageType, endpoint);
        if (executor is Executor e)
        {
            return e.WrapWithMessageTracking(Breaker);
        }

        // GH-5695. Each copy a partitioned slot runs counts toward the breaker
        if (executor is PartitionedGroupExecutor group)
        {
            return group.WrapWithMessageTracking(Breaker);
        }

        return executor;
    }
}

internal class CircuitBreakerWrappedMessageHandler : IMessageHandler
{
    private readonly IMessageHandler _inner;
    private readonly IMessageSuccessTracker _tracker;

    public CircuitBreakerWrappedMessageHandler(IMessageHandler inner, IMessageSuccessTracker tracker)
    {
        _inner = inner;
        _tracker = tracker;
    }

    public LogLevel ProcessingLogLevel => _inner.ProcessingLogLevel;

    public async Task HandleAsync(MessageContext context, CancellationToken cancellation)
    {
        try
        {
            await _inner.HandleAsync(context, cancellation);
            await _tracker.TagSuccessAsync();
        }
        catch (Exception e)
        {
            await _tracker.TagFailureAsync(e);
            throw;
        }
    }

    public Type MessageType => _inner.MessageType;

    public LogLevel SuccessLogLevel => _inner.SuccessLogLevel;

    public LogLevel FailureLogLevel => _inner.FailureLogLevel;

    public bool TelemetryEnabled => _inner.TelemetryEnabled;
}

internal interface IMessageSuccessTracker
{
    Task TagSuccessAsync();
    Task TagFailureAsync(Exception ex);
}

internal class CircuitBreaker : IAsyncDisposable, IMessageSuccessTracker
{
    private readonly BatchingChannel<object> _batching;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly IListenerCircuit _circuit;
    private readonly List<Generation> _generations = new();
    private readonly IExceptionMatch _match;
    private readonly Block<object[]> _processingBlock;
    private readonly double _ratio;
    private readonly IWolverineObserver? _observer;
    private bool _disposed;

    // GH-5446. 1 from the moment this breaker trips until the listener it paused accepts messages again, or until
    // a pause the breaker did not cause supersedes its own. Claimed with an exchange so that one trip is reported
    // as exactly one reset, however many starts race to report it.
    private int _awaitingReset;

    // GH-6821: the failure-tracking generations age on the application's clock
    private readonly TimeProvider _clock;

    public CircuitBreaker(CircuitBreakerOptions options, IListenerCircuit circuit, IWolverineObserver? observer = null,
        TimeProvider? clock = null)
    {
        _clock = clock ?? TimeProvider.System;
        Options = options;
        _match = options.ToExceptionMatch();
        _circuit = circuit;
        _observer = observer;

        _processingBlock = new Block<object[]>(processExceptionsAsync);
        _batching = new BatchingChannel<object>(options.SamplingPeriod, _processingBlock);

        GenerationPeriod = ((int)Math.Floor(Options.TrackingPeriod.TotalSeconds / 4)).Seconds();

        _ratio = Options.FailurePercentageThreshold / 100.0;
    }

    public CircuitBreakerOptions Options { get; }

    public TimeSpan GenerationPeriod { get; set; }

    public IReadOnlyList<Generation> CurrentGenerations => _generations;

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
            return;
        _disposed = true;
        await _cancellation.CancelAsync();
        _processingBlock.Complete();
        await _batching.DisposeAsync();
        _cancellation.Dispose();
    }

    public Task TagSuccessAsync()
    {
        return _batching.PostAsync(this).AsTask();
    }

    public Task TagFailureAsync(Exception ex)
    {
        return _batching.PostAsync(ex).AsTask();
    }

    public bool ShouldStopProcessing()
    {
        int failures = 0, totals = 0;
        foreach (var generation in _generations)
        {
            failures += generation.Failures;
            totals += generation.Total;
        }

        if (totals < Options.MinimumThreshold)
        {
            return false;
        }

        return failures / (double)totals >= _ratio;
    }

    private Task processExceptionsAsync(object[] tokens, CancellationToken _)
    {
        return ProcessExceptionsAsync(_clock.GetUtcNow(), tokens).AsTask();
    }

    public ValueTask ProcessExceptionsAsync(DateTimeOffset time, object[] tokens)
    {
        var failures = 0;
        foreach (var token in tokens)
        {
            if (token is Exception ex && _match.Matches(ex))
            {
                failures++;
            }
        }

        return UpdateTotalsAsync(time, failures, tokens.Length);
    }

    public async ValueTask UpdateTotalsAsync(DateTimeOffset time, int failures, int total)
    {
        var generation = DetermineGeneration(time);
        generation.Failures += failures;
        generation.Total += total;

        if (failures > 0 && ShouldStopProcessing())
        {
            // Marked BEFORE the pause, because the pause installs the restart: with a short PauseTime the listener
            // can be accepting again before PauseWithDrainAsync even returns
            Volatile.Write(ref _awaitingReset, 1);

            await _circuit.PauseWithDrainAsync(Options.PauseTime);

            if (_observer != null)
            {
                await _observer.CircuitBreakerTripped(_circuit.Endpoint, Options);
            }
        }
    }

    public Generation DetermineGeneration(DateTimeOffset now)
    {
        _generations.RemoveAll(x => x.IsExpired(now));

        for (var i = _generations.Count - 1; i >= 0; i--)
        {
            if (_generations[i].IsActive(now))
            {
                return _generations[i];
            }
        }

        var generation = new Generation(now, this);
        _generations.Add(generation);
        return generation;
    }

    public void Reset()
    {
        _generations.Clear();
    }

    /// <summary>
    /// GH-5446. True between a trip and the reset it is waiting for. Test seam.
    /// </summary>
    internal bool IsAwaitingReset => Volatile.Read(ref _awaitingReset) == 1;

    /// <summary>
    /// GH-5446. A pause this breaker did not cause -- an operator's, or a handler's AndPauseProcessing -- has replaced
    /// the breaker's own, so the start that ends it is not a breaker recovery and must not be reported as one.
    /// </summary>
    internal void PauseSuperseded()
    {
        Volatile.Write(ref _awaitingReset, 0);
    }

    /// <summary>
    /// GH-5446. Called by the listener circuit every time it becomes Accepting. Raises
    /// <see cref="IWolverineObserver.CircuitBreakerReset(Endpoint, CircuitBreakerResetReason)" /> only when this
    /// breaker's pause is the one ending, and only once per trip. An observer that throws is logged and swallowed:
    /// the listener is already accepting, and a failed notification must not fail the start that got it there.
    /// </summary>
    internal async ValueTask ListenerResumedAsync(CircuitBreakerResetReason reason, ILogger logger)
    {
        if (Interlocked.Exchange(ref _awaitingReset, 0) == 0) return;
        if (_observer == null) return;

        try
        {
            await _observer.CircuitBreakerReset(_circuit.Endpoint, reason);
        }
        catch (Exception e)
        {
            logger.LogError(e, "Error notifying the observer that the circuit breaker for {Uri} has reset",
                _circuit.Endpoint.Uri);
        }
    }

    internal class Generation
    {
        public Generation(DateTimeOffset start, CircuitBreaker parent)
        {
            Start = start;
            Expires = start.Add(parent.Options.TrackingPeriod);
            End = start.Add(parent.GenerationPeriod);
        }

        public DateTimeOffset Start { get; }
        public DateTimeOffset Expires { get; }

        public int Failures { get; set; }
        public int Total { get; set; }
        public DateTimeOffset End { get; set; }

        public bool IsExpired(DateTimeOffset now)
        {
            return now > Expires;
        }

        public bool IsActive(DateTimeOffset now)
        {
            return now >= Start && now < End;
        }

        public override string ToString()
        {
            return $"{nameof(Start)}: {Start}, {nameof(Expires)}: {Expires}, {nameof(End)}: {End}";
        }
    }
}