using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using NSubstitute;
using Shouldly;
using Wolverine.Runtime.Agents;
using Xunit;
using IProjectionDaemon = JasperFx.Events.Daemon.IProjectionDaemon;

namespace CoreTests.Runtime.Agents;

/// <summary>
/// GH-6055. A monitoring tool acts on a distributed projection through <see cref="IEventSubscriptionAgent" /> on the
/// node that owns the shard. Rebuilding one identity there goes to the shard's own daemon with the shard's own
/// tenant, so the caller passes only the identity.
/// </summary>
public class event_subscription_agent_rebuild_identity_6055
{
    private readonly IProjectionDaemon _daemon = Substitute.For<IProjectionDaemon>();

    [Fact]
    public async Task a_store_global_shard_rebuilds_the_identity_in_its_own_projection()
    {
        var expected = new IdentityRebuildResult(42, ActionType.Store);
        var identity = Guid.NewGuid();
        _daemon.RebuildIdentityAsync("Incident", null, identity, Arg.Any<CancellationToken>()).Returns(expected);

        IEventSubscriptionAgent agent = new EventSubscriptionAgent(
            new Uri("event-subscriptions://marten/incident/all"), new ShardName("Incident"), _daemon);

        var result = await agent.RebuildIdentityAsync(identity, CancellationToken.None);

        result.ShouldBe(expected);
    }

    [Fact]
    public async Task a_per_tenant_shard_rebuilds_the_identity_in_its_own_tenant()
    {
        var expected = new IdentityRebuildResult(7, ActionType.Store);
        _daemon.RebuildIdentityAsync("Incident", "tenant-a", "INC-1", Arg.Any<CancellationToken>()).Returns(expected);

        IEventSubscriptionAgent agent = new EventSubscriptionAgent(
            new Uri("event-subscriptions://marten/incident/all/tenant-a"),
            new ShardName("Incident", ShardName.All, 1, "tenant-a"), _daemon);

        var result = await agent.RebuildIdentityAsync("INC-1", CancellationToken.None);

        result.ShouldBe(expected);
    }

    [Fact]
    public async Task an_agent_that_does_not_implement_it_refuses()
    {
        IEventSubscriptionAgent agent = Substitute.ForPartsOf<NotImplementingAgent>();

        await Should.ThrowAsync<NotSupportedException>(() => agent.RebuildIdentityAsync("x", CancellationToken.None));
    }

    public abstract class NotImplementingAgent : IEventSubscriptionAgent
    {
        public abstract Task StartAsync(CancellationToken cancellationToken);
        public abstract Task StopAsync(CancellationToken cancellationToken);
        public abstract Uri Uri { get; }
        public abstract JasperFx.AgentStatus Status { get; }
        public abstract Task RebuildAsync(CancellationToken cancellationToken);

        public abstract Task<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckResult> CheckHealthAsync(
            Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckContext context,
            CancellationToken cancellationToken = default);
    }
}
