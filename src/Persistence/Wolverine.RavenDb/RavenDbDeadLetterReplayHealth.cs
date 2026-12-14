using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Wolverine.RavenDb;

/// <summary>
/// The state of this node's RavenDB dead letter replay worker
/// </summary>
public enum RavenDbDeadLetterReplayState
{
    /// <summary>
    /// Replay does not run on this node: it is warming up, has no Messaging workload, or has not started yet
    /// </summary>
    NotRunning,

    /// <summary>
    /// The worker is connected, or waiting for another node's worker to free the subscription
    /// </summary>
    Running,

    /// <summary>
    /// The last attempt failed and the worker is waiting to retry
    /// </summary>
    Retrying,

    /// <summary>
    /// The subscription is disabled in RavenDB. Wolverine leaves it disabled and checks again periodically
    /// </summary>
    SubscriptionDisabled,

    /// <summary>
    /// A subscription with the reserved name exists with another query or archive policy. Wolverine leaves it
    /// alone and checks again periodically
    /// </summary>
    DefinitionMismatch
}

/// <summary>
/// GH-6545. Health of the RavenDB dead letter replay worker on this node. Registered as a singleton by
/// <c>UseRavenDbPersistence()</c> and folded into the RavenDB durability agent's health check. It is also an
/// <see cref="IHealthCheck" /> of its own, for an application that wants it as a separate check.
/// Replay problems never stop message handling, so the worst this reports is Degraded.
/// </summary>
public sealed class RavenDbDeadLetterReplayHealth : IHealthCheck
{
    private readonly object _lock = new();
    private RavenDbDeadLetterReplayState _state = RavenDbDeadLetterReplayState.NotRunning;
    private string? _lastError;
    private int _consecutiveFailures;
    private long _skippedDeadLetters;

    public RavenDbDeadLetterReplayState State
    {
        get
        {
            lock (_lock) return _state;
        }
    }

    public int ConsecutiveFailures
    {
        get
        {
            lock (_lock) return _consecutiveFailures;
        }
    }

    /// <summary>
    /// Dead letters this node left in the dead letter queue because they could not be replayed: an unreadable
    /// body, or an inbox identity already in use
    /// </summary>
    public long SkippedDeadLetters => Interlocked.Read(ref _skippedDeadLetters);

    public string? LastError
    {
        get
        {
            lock (_lock) return _lastError;
        }
    }

    internal void MarkRunning()
    {
        lock (_lock)
        {
            _state = RavenDbDeadLetterReplayState.Running;
            _consecutiveFailures = 0;
            _lastError = null;
        }
    }

    internal void MarkNotRunning()
    {
        lock (_lock)
        {
            _state = RavenDbDeadLetterReplayState.NotRunning;
        }
    }

    internal int RecordFailure(Exception exception)
    {
        lock (_lock)
        {
            _state = RavenDbDeadLetterReplayState.Retrying;
            _lastError = exception.Message;
            return ++_consecutiveFailures;
        }
    }

    internal int RecordUnavailable(RavenDbDeadLetterReplayState state, string reason)
    {
        lock (_lock)
        {
            _state = state;
            _lastError = reason;
            return ++_consecutiveFailures;
        }
    }

    internal void RecordSkipped()
    {
        Interlocked.Increment(ref _skippedDeadLetters);
    }

    public HealthCheckResult Evaluate()
    {
        lock (_lock)
        {
            var data = new Dictionary<string, object>
            {
                ["state"] = _state.ToString(),
                ["consecutiveFailures"] = _consecutiveFailures,
                ["skippedDeadLetters"] = Interlocked.Read(ref _skippedDeadLetters)
            };

            return _state switch
            {
                RavenDbDeadLetterReplayState.Retrying => HealthCheckResult.Degraded(
                    $"RavenDB dead letter replay failed {_consecutiveFailures} time(s) in a row and is retrying: {_lastError}",
                    data: data),
                RavenDbDeadLetterReplayState.SubscriptionDisabled or RavenDbDeadLetterReplayState.DefinitionMismatch =>
                    HealthCheckResult.Degraded($"RavenDB dead letter replay is not running: {_lastError}", data: data),
                _ => HealthCheckResult.Healthy(null, data)
            };
        }
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        return Task.FromResult(Evaluate());
    }
}
