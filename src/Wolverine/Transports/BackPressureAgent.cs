using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime.Agents;

namespace Wolverine.Transports;

internal class BackPressureAgent : IDisposable
{
    // At the 2 second sweep interval, this logs roughly once a minute while latched
    internal const int LatchedChecksPerReminder = 30;

    // GH-7118. How often a paused NativeAck listener checks whether it can receive again. The sweep's 2 seconds would
    // leave a fast listener idle: at 1,000 messages a second the last 500 are gone after half a second
    internal static readonly TimeSpan PromptResumeInterval = TimeSpan.FromMilliseconds(100);

    private readonly IListeningAgent _agent;
    private readonly Endpoint _endpoint;
    private readonly IWolverineObserver _observer;
    private readonly ILogger _logger;
    // GH-4321: the shared runtime sweeper replaced the per-endpoint System.Timers.Timer; null in
    // unit tests that drive CheckNowAsync directly
    private readonly BackPressureSweeper? _sweeper;
    private int _latchedChecks;
    private volatile bool _disposed;

    public BackPressureAgent(IListeningAgent agent, Endpoint endpoint, IWolverineObserver observer, ILogger logger,
        BackPressureSweeper? sweeper = null)
    {
        _agent = agent;
        _endpoint = endpoint;
        _observer = observer;
        _logger = logger;
        _sweeper = sweeper;
    }

    public void Dispose()
    {
        _disposed = true;
        _sweeper?.Unregister(this);
    }

    public void Start()
    {
        _sweeper?.Register(this);
    }

    internal async Task CheckSafelyAsync()
    {
        // An exception escaping CheckNowAsync from the timer used to be an unobserved ValueTask
        // fault — a listener whose restart kept throwing simply never resumed, with nothing in the
        // logs (GH CritterWatch#922). The timer keeps firing, so log and let the next interval retry.
        try
        {
            await CheckNowAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Back pressure check failed for listener at {Uri} (status {Status}, local count {Count}). Will retry on the next interval",
                _endpoint.Uri, _agent.Status, _agent.QueueCount);
        }
    }

    // Resuming a listener that was paused in place costs nothing, unlike rebuilding one, so it doesn't wait for the
    // sweep. If this check fails, the sweep is still there
    private async Task resumePromptlyAsync()
    {
        while (!_disposed && _agent.Status == ListeningStatus.TooBusy)
        {
            if (_agent.QueueCount <= _endpoint.BufferingLimits.Restart)
            {
                await CheckSafelyAsync();
                return;
            }

            await Task.Delay(PromptResumeInterval);
        }
    }

    public async ValueTask CheckNowAsync()
    {
        // Update the queue activity heuristic for stale listener detection
        if (_agent is ListeningAgent la)
        {
            la.UpdateQueueCountObservation();
        }

        // CritterWatch#942 — a terminally faulted receiver (jasperfx#506) can never make progress:
        // its QueueCount is frozen (so a latched listener never resumes) and every post from the
        // receive loop throws (so an Accepting listener receives and drops messages forever). This
        // periodic check is the one reliable place to notice and force the full teardown/rebuild
        // that RestartAsync(force) already knows how to do.
        if (_agent.ReceiverHasFaulted)
        {
            _logger.LogCritical(
                "The receiver for the listener at {Uri} has terminally faulted; forcing a full listener rebuild",
                _endpoint.Uri);
            _latchedChecks = 0;
            await _agent.RestartAsync(force: true);
            return;
        }

        if (_agent.Status is ListeningStatus.Accepting or ListeningStatus.Unknown)
        {
            _latchedChecks = 0;

            if (_agent.QueueCount > _endpoint.BufferingLimits.Maximum)
            {
                await _observer.BackPressureTriggered(_endpoint, _agent);
                await _agent.MarkAsTooBusyAndStopReceivingAsync();

                if (_endpoint.Mode == EndpointMode.NativeAck && _agent is ListeningAgent { IsPausedInPlace: true })
                {
                    _ = resumePromptlyAsync();
                }
            }
        }
        else if (_agent.Status == ListeningStatus.TooBusy)
        {
            if (_agent.QueueCount <= _endpoint.BufferingLimits.Restart)
            {
                _latchedChecks = 0;

                // GH-4866. A ListeningAgent re-checks that it is still TooBusy, and that no stop is under way, under
                // its own lock. The two reads above are not enough: a stop drops the receiver before it drains, so a
                // listener being given up reads TooBusy with a count of 0 until the drain is over.
                if (_agent is ListeningAgent listeningAgent)
                {
                    if (!await listeningAgent.ResumeFromBackPressureAsync()) return;
                }
                else
                {
                    await _agent.StartAsync();
                }

                await _observer.BackPressureLifted(_endpoint);
            }
            else if (++_latchedChecks % LatchedChecksPerReminder == 0)
            {
                // A latched listener used to log exactly one line at the moment it stopped and then
                // nothing forever — operators watching a queue grow for 40 minutes had no way to tell
                // "still draining" from "wedged" (GH CritterWatch#922). Say so, with the numbers the
                // resume decision is actually made from.
                _logger.LogWarning(
                    "Listener at {Uri} is still latched by back pressure after {Seconds:N0}s: local count {Count} has not dropped to the restart threshold {Restart}. If the count is not falling, the local queue is not draining",
                    _endpoint.Uri, _latchedChecks * 2, _agent.QueueCount, _endpoint.BufferingLimits.Restart);
            }
        }
        else
        {
            _latchedChecks = 0;
        }
    }
}
