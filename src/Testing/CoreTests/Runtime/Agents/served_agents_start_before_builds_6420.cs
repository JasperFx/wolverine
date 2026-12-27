using CoreTests.Transports;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using System.Collections.Concurrent;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     marten#6420. A node that comes in with a new projection version is given its share of the build at once, and a
///     moment later what a node of the release before it served. The start commands of a node run one batch at a time, so
///     the served agents waited for every batch of the build. With 400 agents of each version on two nodes, readers got
///     nothing new for 16 seconds.
/// </summary>
public class served_agents_start_before_builds_6420
{
    private static readonly NodeDestination Node = new(Guid.NewGuid(), "fake://node".ToUri());
    private static readonly NodeDestination Other = new(Guid.NewGuid(), "fake://other".ToUri());

    private static Uri agent(int version, int number) => new($"event-subscriptions://marten/main/db/trip/all/v{version}/t{number}");
    private static Uri[] agents(int version, int from, int count)
        => Enumerable.Range(from, count).Select(x => agent(version, x)).ToArray();

    // Runs the first command only once everything else is queued, and records the order
    private static async Task<IReadOnlyList<IAgentCommand>> runAsync(Func<Uri, bool> isBuilding,
        Action<AgentCommandDispatcher> whileTheFirstRuns, int expected)
    {
        var order = new ConcurrentQueue<IAgentCommand>();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var busy = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var dispatcher = new AgentCommandDispatcher(async (command, _) =>
        {
            order.Enqueue(command);
            busy.TrySetResult();
            await gate.Task;
            if (order.Count == expected) done.TrySetResult();
            return AgentCommands.Empty;
        }, NullLogger.Instance, TestContext.Current.CancellationToken) { IsBuilding = isBuilding };

        dispatcher.Enqueue(new AssignAgents(Node, agents(2, 0, 2)));
        await busy.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        whileTheFirstRuns(dispatcher);
        gate.SetResult();
        await done.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        return order.ToArray();
    }

    [Fact]
    public async Task what_is_served_goes_before_the_builds_that_were_already_waiting()
    {
        var build = new AssignAgents(Node, agents(2, 10, 2));
        var nextBuild = new AssignAgent(agent(2, 20), Node);
        var served = new AssignAgents(Node, agents(1, 0, 2));
        var nextServed = new AssignAgent(agent(1, 20), Node);

        var order = await runAsync(x => x.AbsolutePath.Contains("/v2/"), dispatcher =>
        {
            dispatcher.Enqueue(build);
            dispatcher.Enqueue(nextBuild);
            dispatcher.Enqueue(served);
            dispatcher.Enqueue(nextServed);
        }, 5);

        order.Skip(1).ShouldBe([served, nextServed, build, nextBuild]);
    }

    [Fact]
    public async Task commands_about_one_agent_stay_in_order_when_its_version_is_promoted_in_between()
    {
        var promoted = false;
        var start = new AssignAgent(agent(2, 10), Node);
        var stop = new StopRemoteAgent(agent(2, 10), Node);

        var order = await runAsync(_ => !promoted, dispatcher =>
        {
            dispatcher.Enqueue(start);
            promoted = true;
            dispatcher.Enqueue(stop);
        }, 3);

        // The other way around the stop finds nothing to stop, and the agent is left running
        order.Skip(1).ShouldBe([start, stop]);
    }

    [Fact]
    public async Task a_command_that_has_to_wait_makes_the_later_ones_about_its_agents_wait_too()
    {
        var promoted = false;
        var start = new AssignAgent(agent(2, 10), Node);
        var both = new StopRemoteAgents(Node, [agent(2, 10), agent(1, 10)]);
        var again = new AssignAgent(agent(1, 10), Node);

        var order = await runAsync(_ => !promoted, dispatcher =>
        {
            dispatcher.Enqueue(start);
            promoted = true;
            dispatcher.Enqueue(both);
            dispatcher.Enqueue(again);
        }, 4);

        order.Skip(1).ShouldBe([start, both, again]);
    }

    // Every tenant has both versions, side by side as a store lists them
    private static readonly Uri[] BothVersions = Enumerable.Range(0, 8).SelectMany(x => new[] { agent(2, x), agent(1, x) }).ToArray();

    private static (NodeAgentController Leader, WolverineNode Self) theLeader()
    {
        var options = new WolverineOptions { ApplicationAssembly = typeof(served_agents_start_before_builds_6420).Assembly };
        options.Transports.NodeControlEndpoint = new FakeEndpoint("fake://self".ToUri(), EndpointRole.System);
        options.Durability.DurabilityAgentEnabled = false;
        options.Durability.AgentStartBatchSize = 5;

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        runtime.DurabilitySettings.Returns(options.Durability);
        runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        var controller = new NodeAgentController(runtime, Substitute.For<INodeAgentPersistence>(),
            [new Family(BothVersions)], NullLogger<NodeAgentController>.Instance, CancellationToken.None);

        var self = new WolverineNode
        {
            NodeId = options.UniqueNodeId, AssignedNodeNumber = 1, ControlUri = options.Transports.NodeControlEndpoint!.Uri
        };
        self.Capabilities.AddRange(BothVersions);
        self.Capabilities.Add(new Uri("wolverine://projection-building/marten/main/trip/all/v2"));

        return (controller, self);
    }

    [Fact]
    public async Task the_leader_never_puts_what_is_served_in_one_batch_with_a_build()
    {
        var (controller, self) = theLeader();
        var commands = await controller.EvaluateAssignmentsAsync([self], new AgentRestrictions());

        var batches = commands.OfType<AssignAgents>().ToArray();
        batches.SelectMany(x => x.AgentIds).Count().ShouldBe(16);
        batches.ShouldAllBe(x => x.AgentIds.Select(controller.IsBuilding).Distinct().Count() == 1);
        controller.IsBuilding(agent(2, 1)).ShouldBeTrue();
        controller.IsBuilding(agent(1, 1)).ShouldBeFalse();
    }

    // A node that leaves hands its agents over one by one, so there it matters most what goes first
    [Fact]
    public async Task a_leaving_node_hands_over_what_is_served_before_what_it_builds()
    {
        var (controller, self) = theLeader();
        var leaving = new WolverineNode { NodeId = Guid.NewGuid(), AssignedNodeNumber = 2, ControlUri = "fake://leaving".ToUri() };
        leaving.Capabilities.AddRange(NodeAgentController.LeavingCapabilities());
        leaving.ActiveAgents.AddRange(BothVersions);

        var commands = await controller.EvaluateAssignmentsAsync([self, leaving], new AgentRestrictions());

        var handOvers = commands.OfType<HandOver>().ToArray();
        handOvers.SelectMany(x => x.AgentUris).ShouldBe(BothVersions, ignoreOrder: true);
        handOvers.Select(x => x.AgentUris.Select(controller.IsBuilding).Distinct().ShouldHaveSingleItem()).ShouldBe([false, true]);
    }

    private class Family(Uri[] agents) : IAgentFamily
    {
        public string Scheme => EventSubscriptionAgentFamily.SchemeName;
        public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync() => new(agents);
        public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync() => new(agents);
        public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime runtime) => throw new NotSupportedException();

        public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments)
        {
            assignments.DistributeEvenlyWithBlueGreenSemantics(Scheme);
            return ValueTask.CompletedTask;
        }
    }
}
