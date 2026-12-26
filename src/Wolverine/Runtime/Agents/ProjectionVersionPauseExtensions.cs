using JasperFx.Events;

namespace Wolverine.Runtime.Agents;

/// <summary>
///     Pause and resume one version of a projection or subscription shard everywhere it runs: every database and every
///     tenant of its event store, including databases and tenants added while the pause stands.
/// </summary>
public static class ProjectionVersionPauseExtensions
{
    /// <summary>
    ///     Pause version <paramref name="version" /> of the <paramref name="projectionName" /> /
    ///     <paramref name="shardKey" /> shard of <paramref name="store" /> in every database and for every tenant, with
    ///     one version-wide restriction
    ///     (<see cref="EventSubscriptionAgentFamily.VersionPatternUriFor(EventStoreIdentity, string, string, uint)" />).
    ///     Like any pause, it is durable and cluster-wide, and every agent it covers has been stopped when this returns.
    ///     While any live node runs a Wolverine older than 7.5, it also writes an exact pause for each agent the pattern
    ///     covers now, so an older leader honours it too.
    /// </summary>
    /// <param name="agents">The runtime's agents, <c>host.GetRuntime().Agents</c></param>
    /// <param name="store">The event store, as <c>IEventStore.Identity</c> gives it</param>
    /// <param name="projectionName">The projection or subscription name</param>
    /// <param name="version">The projection version; 1 for an unversioned projection</param>
    /// <param name="shardKey">The shard key, <c>"All"</c> for a projection with one shard</param>
    /// <param name="cancellationToken"></param>
    public static Task PauseProjectionVersionAsync(this IAgentRuntime agents, EventStoreIdentity store,
        string projectionName, uint version, string shardKey = "All", CancellationToken cancellationToken = default)
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PauseAgent(EventSubscriptionAgentFamily.VersionPatternUriFor(store, projectionName, shardKey, version));
        return agents.ApplyRestrictionsAsync(restrictions, cancellationToken);
    }

    /// <summary>
    ///     Resume a version paused with <see cref="PauseProjectionVersionAsync" />: removes the version-wide restriction
    ///     and any exact pauses it wrote for older nodes. An exact pause an operator applied to one of its agents on its
    ///     own stays in force.
    /// </summary>
    public static Task ResumeProjectionVersionAsync(this IAgentRuntime agents, EventStoreIdentity store,
        string projectionName, uint version, string shardKey = "All", CancellationToken cancellationToken = default)
    {
        var pattern = EventSubscriptionAgentFamily.VersionPatternUriFor(store, projectionName, shardKey, version);
        var restrictions = new AgentRestrictions([new AgentRestriction(Guid.NewGuid(), pattern, AgentRestrictionType.None, 0)]);
        return agents.ApplyRestrictionsAsync(restrictions, cancellationToken);
    }
}
