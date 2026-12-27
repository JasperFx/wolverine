using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine.Util;

namespace Wolverine.Runtime;

public partial class WolverineRuntime
{
    private readonly object _leavingLock = new();
    private Task? _leavingCluster;

    // GH-6925: the stop signal can come before there is a controller to act on it. See registerLocalNodeAsync
    private volatile bool _stopSignalReceived;

    // GH-6925: released to have the health check loop run now instead of at its next interval
    private readonly SemaphoreSlim _healthCheckRequested = new(0);

    private TimeSpan _shutdownWindow = 30.Seconds();

    // GH-6925: read during startup, because a host that is disposed without a stop has no services left to ask
    private void rememberShutdownWindow()
    {
        if (_container.Services.GetService(typeof(IOptions<HostOptions>)) is IOptions<HostOptions> options)
        {
            _shutdownWindow = options.Value.ShutdownTimeout;
        }
    }

    /// <inheritdoc />
    public Task LeaveClusterAsync(CancellationToken cancellationToken = default)
        => beginLeavingCluster(requestedByApplication: true).WaitAsync(cancellationToken);

    /// <summary>
    ///     GH-6925. Runs once, however it was started: by the application, by the stop signal, or by the shutdown itself
    ///     when neither came. Never throws.
    ///
    ///     <para>Opt-in: the stop signal and the shutdown only start it with
    ///     <see cref="DurabilitySettings.HandOverAgentsOnShutdown" />. Without it a node stops exactly as before. An
    ///     application that calls <see cref="LeaveClusterAsync" /> has asked for it in so many words, so that works either
    ///     way, and the shutdown that follows waits for the leave it began.</para>
    /// </summary>
    private Task beginLeavingCluster(bool requestedByApplication = false)
    {
        // One that has begun is waited for whatever started it
        lock (_leavingLock)
        {
            if (_leavingCluster != null) return _leavingCluster;
        }

        if (!requestedByApplication && !Options.Durability.HandOverAgentsOnShutdown) return Task.CompletedTask;

        var controller = NodeController;
        if (Options.Durability.Mode != DurabilityMode.Balanced || controller == null || StopMode != StopMode.Normal)
        {
            return Task.CompletedTask;
        }

        var timeout = handOverTimeout();
        if (timeout <= TimeSpan.Zero) return Task.CompletedTask;

        lock (_leavingLock)
        {
            if (_leavingCluster != null) return _leavingCluster;

            // Right away, so a node that is just starting registers as leaving
            controller.IsLeaving = true;
            return _leavingCluster = DetachedTask.Run(() => leaveClusterAsync(controller, timeout));
        }
    }

    private async Task leaveClusterAsync(Agents.NodeAgentController controller, TimeSpan timeout)
    {
        try
        {
            await controller.LeaveAsync(timeout, _agentCancellation.Token);
        }
        catch (OperationCanceledException)
        {
            // The shutdown went ahead without it
        }
        catch (Exception e)
        {
            // What was not handed over is placed again once this node is gone, as it is without any of this
            Logger.LogWarning(e, "Node {NodeNumber} could not hand its agents over before stopping",
                Options.Durability.AssignedNodeNumber);
        }
    }

    private TimeSpan handOverTimeout()
    {
        if (Options.Durability.NodeHandOverTimeout is { } configured) return configured;

        // Leaves a third of the shutdown window for everything that comes after
        return _shutdownWindow > 0.Seconds() && _shutdownWindow < 1.Days() ? _shutdownWindow * 2 / 3 : 20.Seconds();
    }

    internal void RequestHealthCheck()
    {
        if (_healthCheckRequested.CurrentCount == 0) _healthCheckRequested.Release();
    }
}
