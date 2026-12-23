using JasperFx;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using NSubstitute;
using Shouldly;
using Wolverine.Runtime.Agents;
using Xunit;
using ISubscriptionAgent = JasperFx.Events.Daemon.ISubscriptionAgent;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     marten#6420. The daemon stops and starts the shards of two versions of a projection when the side effects go from
///     one to the other. That leaves another agent in the daemon than the one Wolverine was given at the start. Wolverine
///     saw a stopped shard, and restarted one that was running fine.
/// </summary>
public class event_subscription_agent_follows_a_restart_by_the_daemon_6420
{
    private readonly ShardName theShard = new("claims", "all", 53);
    private readonly IProjectionDaemon theDaemon = Substitute.For<IProjectionDaemon>();
    private readonly EventSubscriptionAgent theAgent;
    private readonly ISubscriptionAgent theFirst;
    private readonly ISubscriptionAgent thePriorVersion = agentFor(new ShardName("claims", "all", 52), AgentStatus.Running);

    public event_subscription_agent_follows_a_restart_by_the_daemon_6420()
    {
        theFirst = agentFor(theShard, AgentStatus.Running);
        theDaemon.StartAgentAsync(theShard, Arg.Any<CancellationToken>()).Returns(theFirst);
        theDaemon.CurrentAgents().Returns([theFirst]);
        theAgent = new EventSubscriptionAgent(new Uri("event-subscriptions://marten/main/localhost.db/claims/all/v53"), theShard, theDaemon);
    }

    private static ISubscriptionAgent agentFor(ShardName name, AgentStatus status)
    {
        var agent = Substitute.For<ISubscriptionAgent>();
        agent.Name.Returns(name);
        agent.Status.Returns(status);
        return agent;
    }

    [Fact]
    public async Task it_reads_the_status_of_the_agent_that_took_over()
    {
        await theAgent.StartAsync(TestContext.Current.CancellationToken);

        theFirst.Status.Returns(AgentStatus.Stopped);
        var next = agentFor(theShard, AgentStatus.Running);
        next.ParkedCount.Returns(3);
        theDaemon.CurrentAgents().Returns([thePriorVersion, next]);

        theAgent.Status.ShouldBe(AgentStatus.Running);
        theAgent.ParkedCount.ShouldBe(3);

        next.Status.Returns(AgentStatus.Paused);
        theAgent.Status.ShouldBe(AgentStatus.Paused);
    }

    [Fact]
    public async Task a_shard_that_nobody_started_again_still_reads_stopped()
    {
        await theAgent.StartAsync(TestContext.Current.CancellationToken);

        theFirst.Status.Returns(AgentStatus.Stopped);
        theAgent.Status.ShouldBe(AgentStatus.Stopped);

        theDaemon.CurrentAgents().Returns([thePriorVersion]);
        theAgent.Status.ShouldBe(AgentStatus.Stopped);
    }

    [Fact]
    public async Task an_agent_that_was_stopped_here_stays_stopped()
    {
        await theAgent.StartAsync(TestContext.Current.CancellationToken);
        await theAgent.StopAsync(TestContext.Current.CancellationToken);

        theFirst.Status.Returns(AgentStatus.Stopped);
        var next = agentFor(theShard, AgentStatus.Running);
        theDaemon.CurrentAgents().Returns([next]);

        theAgent.Status.ShouldBe(AgentStatus.Stopped);
    }
}
