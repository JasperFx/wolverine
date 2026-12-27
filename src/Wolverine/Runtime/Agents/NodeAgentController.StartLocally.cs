using Microsoft.Extensions.Logging;
using Wolverine.Util;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    private Task _soloCheckingTask = null!;

    // GH-6964. Set at Solo startup when the durability agent is off and the main message store's schema was never
    // applied: there are no node tables to clear, no envelopes to release and no agent restrictions to read
    private bool _soloStorageIsMissing;

    /// <summary>
    ///     GH-6964. Only asked when the durability agent is off, the one case where startup skipped applying the
    ///     schema. With the agent on, the schema was just applied, and a failure below is a real one. Uses the cheap
    ///     table probe of AutoCreate.None (GH-4166), which throws <see cref="InvalidOperationException" /> for a missing
    ///     table; a database that can't be reached still fails startup as it always did.
    /// </summary>
    private async Task<bool> soloStorageIsMissingAsync()
    {
        if (_runtime.Options.Durability.DurabilityAgentEnabled) return false;

        try
        {
            await _runtime.Storage.Admin.AssertStorageProvisionedAsync(_cancellation.Token);
            return false;
        }
        catch (Exception e) when (isMissingStorage(e))
        {
            _logger.LogInformation(
                "Solo mode is not clearing node records or releasing envelope ownership at startup because the Wolverine message storage is missing and DurabilitySettings.DurabilityAgentEnabled is false, which skips applying it on startup. Apply the message storage with 'resources setup' / IHost.SetupResources() before this node uses durable messaging. {Reason}",
                e.Message);
            return true;
        }
    }

    // A multi-tenanted store probes every database and throws them together
    private static bool isMissingStorage(Exception e)
    {
        return e is InvalidOperationException ||
               (e is AggregateException aggregate && aggregate.InnerExceptions.All(x => x is InvalidOperationException));
    }

    public async Task StartSoloModeAsync()
    {
        // Scope the startup activity to the *initial* assignment work only. Critically,
        // this using block must close before the recurring loop is scheduled below --
        // see GH-3518.
        using (var activity = ShouldTraceHealthCheck()
                   ? WolverineTracing.ActivitySource.StartActivity("wolverine_node_assignments")
                   : null)
        {
            // GH-6964. With the durability agent off, startup applies no message storage schema, so on a database
            // where nothing else applied it the node and envelope tables are not there to clear or release
            _soloStorageIsMissing = await soloStorageIsMissingAsync();

            if (!_soloStorageIsMissing)
            {
                await _runtime.Storage.Nodes.ClearAllAsync(_cancellation.Token);
                await _runtime.Storage.Admin.ReleaseAllOwnershipAsync();

                // GH-5733: every store, not just the main one. A process that crashed left its envelopes owned by
                // node 1 in its ancillary stores (and their tenant databases) too, and this process is node 1 again,
                // so no recovery path would ever see them as anyone else's
                if (_runtime.Stores != null) await _runtime.Stores.ReleaseAllOwnershipOfAncillaryStoresAsync();
            }

            var current = WolverineNode.For(_runtime.Options);

            _runtime.Options.Durability.AssignedNodeNumber = current.AssignedNodeNumber = 1;
            await _observer.NodeStarted();

            await startAllAgentsAsync();
        }

        _soloCheckingTask = startSoloHealthCheckLoop();

        HasStartedInSoloMode = true;
    }

    private Task startSoloHealthCheckLoop()
    {
        // Detached so the AsyncLocal behind Activity.Current is NOT captured into the forked
        // background task. Without this, Task.Run snapshots whatever activity happens to be
        // current at scheduling time and every loop iteration (plus every DB call underneath
        // it) reparents itself to that one long-lived activity for the entire process
        // lifetime -- producing a single unbounded trace. See GH-3518; the helper is GH-4650's
        // generalisation of the same fix. Each tick starts its own fresh, bounded activity
        // below, gated by ShouldTraceHealthCheck() so the sampling period is actually honored
        // in Solo mode.
        return DetachedTask.Run(async () =>
        {
            while (!_cancellation.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(_runtime.Options.Durability.CheckAssignmentPeriod, _cancellation.Token);

                    using var activity = ShouldTraceHealthCheck()
                        ? WolverineTracing.ActivitySource.StartActivity("wolverine_node_assignments")
                        : null;

                    await startAllAgentsAsync();
                }
                catch (OperationCanceledException)
                {
                    // Just done
                }
            }
        }, _cancellation.Token);
    }

    // GH-5458: the Solo loop and an operator's ApplyRestrictionsAsync both run the pass below. Serialized so a
    // loop tick that read the restrictions just before a pause was persisted cannot start the agent again
    // after the operator's pass has stopped it.
    private readonly SemaphoreSlim _soloPassLock = new(1, 1);

    /// <summary>
    ///     GH-5458. Carries the persisted restrictions out on a Solo node right away: stops every running agent
    ///     that is paused and starts every known agent that is not. Solo has no assignment grid, so the
    ///     evaluation that does this in Balanced mode issues nothing here.
    /// </summary>
    internal Task ApplySoloRestrictionsAsync() => startAllAgentsAsync();

    private async Task startAllAgentsAsync()
    {
        await _soloPassLock.WaitAsync(_cancellation.Token);
        try
        {
            await startAllAgentsUnlockedAsync();
        }
        finally
        {
            _soloPassLock.Release();
        }
    }

    private async Task startAllAgentsUnlockedAsync()
    {
        // GH-4672. Solo mode has no assignment grid, so nothing here enforced the paused restrictions that
        // AssignmentGrid.ApplyRestrictions enforces in Balanced. This loop runs every CheckAssignmentPeriod
        // and started every URI a family knows about, so an operator's pause was undone within one period
        // of StopLocallyAsync -- a pause could not be made to stick in a single-instance deployment at all.
        //
        // Read through Storage.Nodes, NOT this controller's own _persistence. They are not the same
        // object: in a Solo host _persistence is a NullNodeAgentPersistence, so a read there answers "no
        // restrictions" forever -- which is how the first cut of this fix changed nothing at all.
        // Storage.Nodes is where ApplyRestrictionsAsync writes the durable row, so it is the one source
        // that agrees with what the operator was told was persisted.
        var paused = await loadRestrictionsAsync();

        // GH-5458: a pause stops the agent, as the assignment grid does in Balanced. Skipping the start alone
        // was not enough: nothing else stops a paused agent in Solo -- ApplyRestrictionsAsync's evaluation has
        // no grid to detach it from -- so a shard paused while running kept advancing indefinitely.
        foreach (var uri in AllRunningAgentUris().Where(paused.IsPaused))
        {
            try
            {
                await StopAgentAsync(uri);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to stop paused agent {AgentUri}", uri);
            }
        }

        foreach (var controller in _agentFamilies.Values)
        {
            // GH-6242: a node with DisableAllExternalListeners runs no listener agents, and would only log the
            // refusal on every tick
            if (_runtime.Options.DisableAllExternalListeners && controller is IExternalListenerAgentFamily)
            {
                continue;
            }

            IReadOnlyList<Uri> allAgents;
            try
            {
                allAgents = await controller.AllKnownAgentsAsync();
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Error trying to reevaluate agent assignments for '{Scheme}' agents",
                    controller.Scheme);
                continue;
            }

            foreach (var uri in allAgents)
            {
                // GH-4672: an operator's pause outranks the family's "everything I know about" answer.
                // A running paused agent was stopped above (GH-5458).
                if (paused.IsPaused(uri))
                {
                    continue;
                }

                try
                {
                    // This is idempotent, so call away!
                    await StartAgentAsync(uri);
                }
                catch (Exception e)
                {
                    // GH-3519: isolate each agent's start so a single agent that cannot start --
                    // e.g. an event-subscription shard that loses a first-assignment startup race
                    // with high-water detection -- does not skip the remaining, healthy sibling
                    // agents in the same family for this reevaluation tick. The wedged agent is
                    // still retried on the next tick; it just no longer takes its siblings down
                    // with it.
                    _logger.LogError(e, "Error trying to start agent {AgentUri}", uri);
                }
            }
        }
    }

    /// <summary>
    ///     GH-4672: the agent restrictions, for the Solo startup loop to skip whatever an operator has paused, by exact URI or by pattern.
    /// </summary>
    /// <remarks>
    ///     A read that fails returns nothing rather than throwing, which deliberately degrades to the
    ///     pre-GH-4672 behaviour of starting everything. Starting an agent an operator wanted paused is a
    ///     nuisance they can repeat the pause for; refusing to start ANY agent because one query failed
    ///     takes a whole single-instance deployment down with it.
    /// </remarks>
    private async Task<AgentRestrictions> loadRestrictionsAsync()
    {
        // GH-6964. No storage, so no restrictions table, and nothing could have been paused through it
        if (_soloStorageIsMissing) return new AgentRestrictions([]);

        try
        {
            var state = await _runtime.Storage.Nodes.LoadNodeAgentStateAsync(_cancellation.Token);
            return UseFamilyPatterns(state.Restrictions);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error trying to load agent restrictions while starting agents locally");
            return new AgentRestrictions([]);
        }
    }
}