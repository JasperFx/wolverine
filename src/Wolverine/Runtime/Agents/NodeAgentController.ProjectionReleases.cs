using Microsoft.Extensions.Logging;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    // marten#6420: what this node's projections looked like when it last advertised its capabilities
    private string _advertisedProjections = string.Empty;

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

        await refreshProjectionReleasesAsync();

        var projections = describeProjections();
        if (projections == _advertisedProjections) return;

        _capabilities = await readCapabilitiesAsync(_runtime.Options);
        await _persistence.ReregisterNodeAsync(buildLocalNode(), _cancellation.Token);

        // Last, so that a failure above is tried again on the next heartbeat
        _advertisedProjections = projections;

        _logger.LogInformation(
            "Node {NodeNumber} is advertising its capabilities again because the rollout of a projection version moved on",
            _runtime.Options.Durability.AssignedNodeNumber);
    }

    private async Task refreshProjectionReleasesAsync()
    {
        foreach (var family in _agentFamilies.Values.OfType<EventSubscriptionAgentFamily>())
        {
            await family.RefreshReleasesAsync(_cancellation.Token);
        }
    }

    // How many shards can be started, which a release only ever adds to, and which versions build next to the one that
    // is served, until they take over from it
    private string describeProjections()
    {
        var families = _agentFamilies.Values.OfType<EventSubscriptionAgentFamily>().ToArray();
        var building = families.SelectMany(x => x.BuildingMarkers()).Select(x => x.AbsoluteUri).Order(StringComparer.Ordinal);

        return $"{families.Sum(x => x.CountStartableShards())} {string.Join(" ", building)}";
    }

    // GH-3954 / GH-4569 / GH-5601: the agents this node can run, plus the node-level markers. See BuildCapabilities.
    private async Task<IReadOnlyList<Uri>> readCapabilitiesAsync(WolverineOptions options)
    {
        var staticFamilies = new List<(IAgentFamily, IReadOnlyList<Uri>)>();
        foreach (var family in _agentFamilies.Values.OfType<IStaticAgentFamily>())
        {
            staticFamilies.Add((family, await family.SupportedAgentsAsync()));
        }

        var capabilities = BuildCapabilities(options.Durability, staticFamilies);

        // marten#6420: a node that advertises no projections has nothing to say about their versions either
        capabilities.AddRange(staticFamilies.Select(x => x.Item1).OfType<EventSubscriptionAgentFamily>()
            .Where(x => options.Durability.NodeRole == NodeRole.Warmup || options.Durability.Runs(x.RequiredWorkload))
            .SelectMany(x => x.BuildingMarkers()));

        return capabilities;
    }
}
