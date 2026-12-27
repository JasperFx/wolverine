using Microsoft.Extensions.Logging;
using Wolverine.Persistence;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    public async Task<AgentCommands> StartLocalAgentProcessingAsync(WolverineOptions options)
    {
        var current = WolverineNode.For(options);

        // marten#6420: which versions this node has is known before it says so, or the leader hands out a version that
        // this node refuses to start
        await refreshProjectionReleasesAsync();

        // marten#6420: counted before the capabilities are read, so a release in between is picked up again on the
        // first heartbeat rather than missed
        _advertisedProjections = describeProjections();

        // GH-3604 / D2: remember the capabilities so we can re-register with them if a peer ever deletes our
        // row out from under us. WolverineNode.For() alone carries none.
        _capabilities = await readCapabilitiesAsync(options);
        current.Capabilities.AddRange(_capabilities);

        // GH-6925: the stop signal came while this node was still starting
        if (_leaving)
        {
            current.Capabilities.Clear();
            current.Capabilities.AddRange(LeavingCapabilities());
        }

        current.AssignedNodeNumber = await _persistence.PersistAsync(current, _cancellation.Token);

        // GH-3698: adopt the assigned number BEFORE the observer writes the NodeStarted record. NodeRecord.For
        // reads it straight off Options.Durability, which until this line still holds the per-process default
        // -- Guid.NewGuid().ToString().GetDeterministicHashCode() -- so every NodeStarted row in a Balanced
        // cluster carried a random node_number unrelated to the node it describes. The Solo path in
        // StartLocally.cs already sets it first.
        _runtime.Options.Durability.AssignedNodeNumber = current.AssignedNodeNumber;

        await _observer.NodeStarted();

        _logger.LogInformation("Starting agents for Node {NodeId} with assigned node id {Id} and Control Uri {ControlUri}",
            options.UniqueNodeId, current.AssignedNodeNumber,current.ControlUri);

        HasStartedLocalAgentWorkflowForBalancedMode = true;

        // GH-6925: or while its row was being written
        if (_leaving && !current.IsLeaving)
        {
            await _persistence.ReregisterNodeAsync(buildLocalNode(), _cancellation.Token);
        }

        return AgentCommands.Empty;
    }

    public bool HasStartedLocalAgentWorkflowForBalancedMode { get; internal set; }
}