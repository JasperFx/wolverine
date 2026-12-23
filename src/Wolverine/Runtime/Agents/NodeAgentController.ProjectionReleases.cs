using Microsoft.Extensions.Logging;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    // marten#6420: how many projection and subscription shards could be started when this node last advertised its
    // capabilities. A release only ever adds to it.
    private int _advertisedShardCount;

    /// <summary>
    ///     marten#6420. A projection version registered with <c>StartWhenReleased()</c> is not among a node's
    ///     capabilities until it is released, and the capabilities are otherwise captured once, at startup. Where
    ///     every node runs the same release that doesn't matter, but in a blue/green cluster the version is only
    ///     ever placed on a node that advertises it. So every node, not just the leader, looks for releases on its
    ///     heartbeat and advertises again when there is one. Reads nothing when no version waits for a release.
    /// </summary>
    internal async Task AdvertiseReleasedProjectionsAsync()
    {
        if (!HasStartedLocalAgentWorkflowForBalancedMode) return;

        foreach (var family in _agentFamilies.Values.OfType<EventSubscriptionAgentFamily>())
        {
            await family.RefreshReleasesAsync(_cancellation.Token);
        }

        var count = countStartableShards();
        if (count == _advertisedShardCount) return;

        _capabilities = await readCapabilitiesAsync(_runtime.Options);
        await _persistence.ReregisterNodeAsync(buildLocalNode(), _cancellation.Token);

        // Last, so that a failure above is tried again on the next heartbeat
        _advertisedShardCount = count;

        _logger.LogInformation(
            "Node {NodeNumber} is advertising its capabilities again because a projection version was released",
            _runtime.Options.Durability.AssignedNodeNumber);
    }

    private int countStartableShards() => _agentFamilies.Values.OfType<EventSubscriptionAgentFamily>()
        .Sum(x => x.CountStartableShards());

    // GH-3954 / GH-4569 / GH-5601: the agents this node can run, plus the node-level markers. See BuildCapabilities.
    private async Task<IReadOnlyList<Uri>> readCapabilitiesAsync(WolverineOptions options)
    {
        var staticFamilies = new List<(IAgentFamily, IReadOnlyList<Uri>)>();
        foreach (var family in _agentFamilies.Values.OfType<IStaticAgentFamily>())
        {
            staticFamilies.Add((family, await family.SupportedAgentsAsync()));
        }

        return BuildCapabilities(options.Durability, staticFamilies);
    }
}
