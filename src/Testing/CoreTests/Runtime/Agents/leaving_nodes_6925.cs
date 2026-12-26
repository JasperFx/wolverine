using Microsoft.Extensions.Time.Testing;
using CoreTests.Transports;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     GH-6925. A node that is leaving the cluster hands its agents over while it still runs. The leader's half: what it
///     decides about a node that carries the marker. The whole thing over real nodes is in PostgresqlTests,
///     node_leaves_the_cluster_6925.
/// </summary>
public class what_the_leader_does_with_a_leaving_node
{
    private static readonly string[] Databases = ["db1", "db2", "db3", "db4", "db5", "db6"];

    private readonly WolverineOptions _options;
    private readonly FakeAgentFamily _family;
    private readonly NodeAgentController _leader;
    private readonly WolverineNode _self;
    private readonly WolverineNode _other;
    private readonly WolverineNode _leaving;

    public what_the_leader_does_with_a_leaving_node()
    {
        _family = new FakeAgentFamily("fake", Databases.SelectMany(db => new[] { $"{db}/a", $"{db}/b", $"{db}/c" }).ToArray())
        {
            Distribution = grid => grid.DistributeByGroupAffinity("fake", uri => uri.Host)
        };

        _options = new WolverineOptions { ApplicationAssembly = GetType().Assembly };
        _options.Transports.NodeControlEndpoint = new FakeEndpoint("fake://self".ToUri(), EndpointRole.System);
        _options.Durability.DurabilityAgentEnabled = false;

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(_options);
        runtime.DurabilitySettings.Returns(_options.Durability);
        runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        _leader = new NodeAgentController(runtime, Substitute.For<INodeAgentPersistence>(), [_family],
            NullLogger<NodeAgentController>.Instance, CancellationToken.None);

        _self = node(1, _options.UniqueNodeId);
        _self.ActiveAgents.Add(NodeAgentController.LeaderUri);
        _other = node(2, Guid.NewGuid());
        _leaving = node(3, Guid.NewGuid());

        _self.ActiveAgents.AddRange(agentsOf("db1", "db2"));
        _other.ActiveAgents.AddRange(agentsOf("db3", "db4"));
        _leaving.ActiveAgents.AddRange(agentsOf("db5", "db6"));
    }

    private WolverineNode node(int number, Guid id)
    {
        var node = new WolverineNode { NodeId = id, AssignedNodeNumber = number, ControlUri = new Uri($"fake://node{number}") };
        node.Capabilities.AddRange(_family.AllAgentUris());
        return node;
    }

    private Uri[] agentsOf(params string[] databases)
        => _family.AllAgentUris().Where(x => databases.Contains(x.Host)).ToArray();

    private static void leaves(WolverineNode node)
    {
        node.Capabilities.Clear();
        node.Capabilities.AddRange(NodeAgentController.LeavingCapabilities());
    }

    private Task<AgentCommands> evaluateAsync(params WolverineNode[] nodes)
        => _leader.EvaluateAssignmentsAsync(nodes, new AgentRestrictions());

    [Fact]
    public async Task hands_over_whole_databases_and_moves_nothing_else()
    {
        leaves(_leaving);

        var commands = await evaluateAsync(_self, _other, _leaving);

        var handOvers = commands.ShouldAllBeOfType<HandOver>();
        handOvers.ShouldAllBe(x => x.OriginalNode.NodeId == _leaving.NodeId);
        handOvers.SelectMany(x => x.AgentUris).ShouldBe(agentsOf("db5", "db6"), ignoreOrder: true);

        var groups = handOvers.SelectMany(x => x.Groups).ToArray();
        groups.Length.ShouldBe(2);
        groups.ShouldAllBe(group => group.Select(x => x.Host).Distinct().Count() == 1);
    }

    [Fact]
    public async Task an_agent_without_a_group_goes_a_few_at_a_time()
    {
        _family.Distribution = null;
        leaves(_leaving);
        _leaving.ActiveAgents.AddRange(_self.ActiveAgents.Where(x => x != NodeAgentController.LeaderUri));
        _self.ActiveAgents.RemoveAll(x => x != NodeAgentController.LeaderUri);

        var handOvers = (await evaluateAsync(_self, _other, _leaving)).ShouldAllBeOfType<HandOver>();

        handOvers.SelectMany(x => x.AgentUris).Count().ShouldBe(12);
        handOvers.SelectMany(x => x.Groups).ShouldAllBe(x => x.Length <= AssignmentGrid.UngroupedHandOverSize);
    }

    [Fact]
    public async Task two_nodes_leaving_at_once_both_hand_over_to_the_one_that_stays()
    {
        leaves(_leaving);
        leaves(_other);

        var handOvers = (await evaluateAsync(_self, _other, _leaving)).ShouldAllBeOfType<HandOver>();

        handOvers.ShouldAllBe(x => x.ActiveNode.NodeId == _self.NodeId);
        handOvers.SelectMany(x => x.AgentUris).ShouldBe(agentsOf("db3", "db4", "db5", "db6"), ignoreOrder: true);
    }

    [Fact]
    public async Task a_new_node_takes_what_the_leaving_one_gives_away()
    {
        leaves(_leaving);
        var newcomer = node(4, Guid.NewGuid());

        var handOvers = (await evaluateAsync(_self, _other, _leaving, newcomer)).ShouldAllBeOfType<HandOver>();

        handOvers.ShouldHaveSingleItem().ActiveNode.NodeId.ShouldBe(newcomer.NodeId);
        handOvers[0].AgentUris.ShouldBe(agentsOf("db5", "db6"), ignoreOrder: true);
    }

    [Fact]
    public async Task an_agent_only_the_leaving_node_can_run_stays_where_it_is()
    {
        // The previous release's version of a projection: no node that stays has it, and neither has the leader
        var previousRelease = new Uri("fake://db5/previous-release");
        leaves(_leaving);
        _leaving.ActiveAgents.Add(previousRelease);

        var commands = await evaluateAsync(_self, _other, _leaving);

        commands.OfType<HandOver>().SelectMany(x => x.AgentUris).ShouldNotContain(previousRelease);
        commands.ShouldAllBeOfType<HandOver>();
        _leader.LastAssignments!.AgentFor(previousRelease).AssignedNode!.NodeId.ShouldBe(_leaving.NodeId);
    }

    [Fact]
    public async Task agents_no_staying_node_runs_the_workload_of_keep_running()
    {
        leaves(_leaving);
        foreach (var node in new[] { _self, _other })
        {
            node.Capabilities.Clear();
            node.Capabilities.Add(NodeAgentController.WorkloadsMarkerFor(NodeWorkloads.Durability)!);
            node.ActiveAgents.RemoveAll(x => x != NodeAgentController.LeaderUri);
        }

        // The agents nothing runs yet have nowhere to go, but those of the leaving node are not stopped for it
        (await evaluateAsync(_self, _other, _leaving)).ShouldBeEmpty();
        _leader.LastAssignments!.AgentFor(agentsOf("db5")[0]).AssignedNode!.NodeId.ShouldBe(_leaving.NodeId);
    }

    [Fact]
    public async Task a_paused_agent_of_a_leaving_node_is_still_stopped()
    {
        leaves(_leaving);
        var paused = agentsOf("db5")[0];
        var restrictions = new AgentRestrictions();
        restrictions.PauseAgent(paused);

        var commands = await _leader.EvaluateAssignmentsAsync([_self, _other, _leaving], restrictions);

        commands.OfType<StopRemoteAgent>().ShouldHaveSingleItem().AgentUri.ShouldBe(paused);
        commands.OfType<HandOver>().SelectMany(x => x.AgentUris).ShouldNotContain(paused);
    }

    [Fact]
    public async Task a_start_sent_just_before_the_node_said_it_was_leaving_goes_elsewhere_at_once()
    {
        // db5 and db6 are sent to the third node, which refuses them because it is leaving
        _leaving.ActiveAgents.Clear();
        var sent = await evaluateAsync(_self, _other, _leaving);
        sent.OfType<AssignAgents>().ShouldHaveSingleItem().Destination.NodeId.ShouldBe(_leaving.NodeId);

        leaves(_leaving);
        var commands = await evaluateAsync(_self, _other, _leaving);

        var handOvers = commands.ShouldAllBeOfType<HandOver>();
        handOvers.SelectMany(x => x.AgentUris).ShouldBe(agentsOf("db5", "db6"), ignoreOrder: true);
        handOvers.ShouldAllBe(x => x.ActiveNode.NodeId != _leaving.NodeId);
    }

    [Fact]
    public async Task a_move_whose_source_is_gone_is_sent_again_to_the_same_node_without_waiting()
    {
        leaves(_leaving);
        var first = (await evaluateAsync(_self, _other, _leaving)).ShouldAllBeOfType<HandOver>()
            .SelectMany(x => x.AgentUris.Select(uri => (uri, x.ActiveNode.NodeId))).ToDictionary(x => x.uri, x => x.NodeId);

        // It stopped with the hand-over half way, and its row and its lane are gone
        var second = await evaluateAsync(_self, _other);

        var assigned = second.ShouldAllBeOfType<AssignAgents>()
            .SelectMany(x => x.AgentIds.Select(uri => (uri, x.Destination.NodeId))).ToDictionary(x => x.uri, x => x.NodeId);
        assigned.ShouldBe(first, ignoreOrder: true);
    }

    [Fact]
    public void a_leader_that_predates_the_marker_sees_a_node_without_workloads()
    {
        NodeAgentController.WorkloadsOf(NodeAgentController.LeavingCapabilities()).ShouldBe(NodeWorkloads.None);
    }

    [Fact]
    public async Task and_so_it_moves_the_agents_with_the_reassignment_it_has()
    {
        // What such a leader does with the row, minus everything that reads the new marker
        _leaving.Capabilities.Clear();
        _leaving.Capabilities.Add(NodeAgentController.WorkloadsMarkerFor(NodeWorkloads.None)!);

        var commands = await evaluateAsync(_self, _other, _leaving);

        commands.ShouldAllBeOfType<ReassignAgents>().SelectMany(x => x.AgentUris)
            .ShouldBe(agentsOf("db5", "db6"), ignoreOrder: true);
    }

    [Fact]
    public void a_leaving_node_that_falls_silent_is_given_up_on_sooner()
    {
        _options.Durability.HealthCheckPollingTime = 10.Seconds();
        _options.Durability.StaleNodeTimeout = 1.Minutes();
        var now = DateTimeOffset.UtcNow;

        _leader.StaleCutoffFor(_leaving, now).ShouldBe(now.AddMinutes(-1));
        leaves(_leaving);
        _leader.StaleCutoffFor(_leaving, now).ShouldBe(now.AddSeconds(-20));

        // Never later than any other node
        _options.Durability.HealthCheckPollingTime = 10.Minutes();
        _leader.StaleCutoffFor(_leaving, now).ShouldBe(now.AddMinutes(-1));
    }
}

/// <summary>
///     GH-6925. The dispatcher's half of a hand-over.
/// </summary>
public class dispatching_a_hand_over
{
    private static readonly NodeDestination Leaving = new(Guid.NewGuid(), new Uri("fake://leaving"));
    private static readonly NodeDestination One = new(Guid.NewGuid(), new Uri("fake://one"));
    private static readonly NodeDestination Two = new(Guid.NewGuid(), new Uri("fake://two"));

    private static Uri agent(string name) => new($"fake://{name}");

    private static async Task waitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException();
            await Task.Delay(10);
        }
    }

    [Fact]
    public async Task the_second_destination_does_not_wait_for_the_first()
    {
        var executing = new List<IAgentCommand>();
        await using var dispatcher = new AgentCommandDispatcher(async (command, token) =>
        {
            lock (executing) executing.Add(command);
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return null;
        }, NullLogger.Instance, TestContext.Current.CancellationToken);

        dispatcher.Enqueue(new HandOver(Leaving, One, [[agent("a")]]));
        dispatcher.Enqueue(new HandOver(Leaving, Two, [[agent("b")]]));
        await waitUntilAsync(() => { lock (executing) return executing.Count == 2; });

        // Either end leaving the cluster ends a hand-over, and only that one
        dispatcher.AbandonLane(One.NodeId);
        await waitUntilAsync(() => !dispatcher.TryFindPendingDestination(agent("a"), out _));
        dispatcher.TryFindPendingDestination(agent("b"), out var pending).ShouldBeTrue();
        pending.ShouldBe(Two.NodeId);

        dispatcher.AbandonLane(Leaving.NodeId);
        await waitUntilAsync(() => !dispatcher.TryFindPendingDestination(agent("b"), out _));
        dispatcher.LaneCount.ShouldBe(0);
    }

    [Fact]
    public async Task a_leader_that_leaves_finishes_what_it_began_and_drops_the_moves_it_had_not()
    {
        var release = new TaskCompletionSource();
        var executed = new List<IAgentCommand>();
        await using var dispatcher = new AgentCommandDispatcher(async (command, _) =>
        {
            lock (executed) executed.Add(command);
            if (command is ReassignAgent)
            {
                await release.Task;
                return [new AssignAgent(agent("a"), Two)];
            }

            return null;
        }, NullLogger.Instance, TestContext.Current.CancellationToken);

        dispatcher.Enqueue(new ReassignAgent(agent("a"), One, Two));
        await waitUntilAsync(() => { lock (executed) return executed.Count == 1; });
        dispatcher.Enqueue(new ReassignAgent(agent("b"), One, Two));

        var quiescing = dispatcher.QuiesceAsync(10.Seconds());
        dispatcher.Enqueue(new ReassignAgent(agent("c"), One, Two));
        quiescing.IsCompleted.ShouldBeFalse();
        release.SetResult();
        await quiescing;

        // The move under way ends with its start, or the agent would be running nowhere
        executed.ShouldBe([new ReassignAgent(agent("a"), One, Two), new AssignAgent(agent("a"), Two)]);
    }

    [Fact]
    public void the_hand_over_message_survives_the_wire()
    {
        var message = new HandOverAgents(new NodeDestination(Guid.NewGuid(), new Uri("dbcontrol://" + Guid.NewGuid())),
        [
            [new Uri("event-subscriptions://marten/main/localhost.db1/trip/all/tenant,with,commas"), agent("a")],
            [agent("b")]
        ]);

        var read = HandOverAgents.Read(message.Write()).ShouldBeOfType<HandOverAgents>();

        read.Destination.ShouldBe(message.Destination);
        read.Groups.Length.ShouldBe(2);
        read.Groups[0].ShouldBe(message.Groups[0]);
        read.Groups[1].ShouldBe(message.Groups[1]);
        read.ShouldBe(message);
    }
}

/// <summary>
///     GH-6925. The leaving node's half: it stops a group, sends its start to the destination, and never lets the same
///     agent run twice.
/// </summary>
public class handing_agents_over
{
    private static readonly NodeDestination One = new(Guid.NewGuid(), new Uri("fake://one"));
    private static readonly NodeDestination Two = new(Guid.NewGuid(), new Uri("fake://two"));

    private readonly FakeAgentFamily _family = new("fake", ["db1/a", "db1/b", "db2/a"]);
    private readonly IWolverineRuntime _runtime = Substitute.For<IWolverineRuntime>();
    private readonly NodeAgentController _controller;
    private readonly List<Uri> _sent = [];
    private readonly INodeAgentPersistence _persistence = Substitute.For<INodeAgentPersistence>();

    public handing_agents_over()
    {
        var options = new WolverineOptions { ApplicationAssembly = GetType().Assembly };
        options.Transports.NodeControlEndpoint = new FakeEndpoint("fake://self".ToUri(), EndpointRole.System);
        options.Durability.DurabilityAgentEnabled = false;

        _runtime.Options.Returns(options);
        _runtime.DurabilitySettings.Returns(options.Durability);
        _runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        _persistence.MarkHealthCheckAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(true);

        _controller = new NodeAgentController(_runtime, _persistence, [_family],
            NullLogger<NodeAgentController>.Instance, CancellationToken.None);
    }

    private void clusterIs(params WolverineNode[] nodes) => _persistence.LoadNodeAgentStateAsync(Arg.Any<CancellationToken>())
        .Returns(new NodeAgentState(nodes, new AgentRestrictions([])));

    private WolverineNode node(Guid id, params Uri[] agents)
    {
        var node = new WolverineNode { NodeId = id, ControlUri = One.ControlUri, LastHealthCheck = DateTimeOffset.UtcNow };
        node.ActiveAgents.AddRange(agents);
        return node;
    }

    private void answers(NodeDestination destination)
    {
        _runtime.Agents.InvokeAsync<AgentPresenceReport>(destination, Arg.Any<QueryAgentPresence>(), Arg.Any<TimeSpan?>())
            .Returns(new AgentPresenceReport([]));
        _runtime.Agents.InvokeAsync<AgentsStarted>(destination, Arg.Any<StartAgents>(), Arg.Any<TimeSpan?>())
            .Returns(call =>
            {
                var uris = call.Arg<IAgentCommand>().ShouldBeOfType<StartAgents>().AgentUris;

                // Never before the copy here is gone
                uris.ShouldAllBe(x => !_controller.Agents.ContainsKey(x));
                lock (_sent) _sent.AddRange(uris);
                return new AgentsStarted(uris);
            });
    }

    private async Task<Uri[][]> runningAsync()
    {
        foreach (var uri in _family.AllAgentUris()) await _controller.StartAgentAsync(uri);
        _controller.IsLeaving = true;
        return _family.AllAgentUris().GroupBy(x => x.Host).Select(x => x.ToArray()).ToArray();
    }

    [Fact]
    public async Task stops_here_and_starts_there()
    {
        answers(One);
        var groups = await runningAsync();

        var started = await _controller.HandOverAsync(One, groups, CancellationToken.None);

        started.ShouldBe(_family.AllAgentUris(), ignoreOrder: true);
        _sent.ShouldBe(_family.AllAgentUris(), ignoreOrder: true);
        _controller.Agents.ShouldBeEmpty();
    }

    [Fact]
    public async Task stops_nothing_for_a_node_that_does_not_answer()
    {
        _runtime.Agents.InvokeAsync<AgentPresenceReport>(One, Arg.Any<QueryAgentPresence>(), Arg.Any<TimeSpan?>())
            .Returns<AgentPresenceReport>(_ => throw new TimeoutException());
        var groups = await runningAsync();

        (await _controller.HandOverAsync(One, groups, CancellationToken.None)).ShouldBeEmpty();

        _controller.Agents.Count.ShouldBe(3);
    }

    [Fact]
    public async Task an_agent_goes_to_one_node_only()
    {
        answers(One);
        answers(Two);
        var groups = await runningAsync();
        await _controller.HandOverAsync(One, groups, CancellationToken.None);
        _sent.Clear();

        // A leader that did not hear about the first one asks for another node
        (await _controller.HandOverAsync(Two, groups, CancellationToken.None)).ShouldBeEmpty();
        _sent.ShouldBeEmpty();
    }

    // Its peers thought it was dead and deleted its row. Without a claim, the leader starts these agents elsewhere while
    // they still run here
    [Fact]
    public async Task claims_what_it_runs_when_its_row_was_deleted()
    {
        await runningAsync();
        _controller.HasStartedLocalAgentWorkflowForBalancedMode = true;
        var hasRow = false;
        _persistence.MarkHealthCheckAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(_ => hasRow);
        _persistence.When(x => x.ReregisterNodeAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>())).Do(_ => hasRow = true);
        _persistence.TryClaimAssignmentAsync(Arg.Any<Guid>(), Arg.Any<Uri>(), Arg.Any<CancellationToken>()).Returns(true);
        clusterIs(node(_runtime.Options.UniqueNodeId, _family.AllAgentUris()));

        await _controller.LeaveAsync(5.Seconds(), TestContext.Current.CancellationToken);
        await _controller.StopAsync(Substitute.For<IMessageBus>());

        var self = _runtime.Options.UniqueNodeId;
        foreach (var uri in _family.AllAgentUris())
        {
            await _persistence.Received(1).TryClaimAssignmentAsync(self, uri, Arg.Any<CancellationToken>());
        }
    }

    [Fact]
    public async Task stops_right_away_what_another_node_runs_by_now()
    {
        await runningAsync();
        var taken = _family.AllAgentUris()[0];
        _runtime.Agents.InvokeAsync<AgentPresenceReport>(One, Arg.Any<QueryAgentPresence>(), Arg.Any<TimeSpan?>())
            .Returns(new AgentPresenceReport([taken]));
        clusterIs(node(_runtime.Options.UniqueNodeId, _family.AllAgentUris().Skip(1).ToArray()), node(One.NodeId, taken));

        await _controller.DoHealthChecksAsync();

        _controller.Agents.Keys.ShouldBe(_family.AllAgentUris().Skip(1), ignoreOrder: true);
    }

    [Fact]
    public async Task starts_nothing_itself_any_more()
    {
        _controller.IsLeaving = true;
        var uri = _family.AllAgentUris()[0];

        (await _controller.StartAgentGuardedAsync(uri, _controller.CurrentCommandSequence)).ShouldBeFalse();
        await Should.ThrowAsync<InvalidAgentException>(() => _controller.StartAgentAsync(uri));
        _controller.Agents.ShouldBeEmpty();
    }
}

/// <summary>
///     GH-6925. In a rolling deploy the older nodes are the next to go, so the newest one takes over from a leader that leaves,
///     whichever of them notices first.
/// </summary>
public class who_succeeds_a_leaving_leader
{
    private readonly WolverineOptions _options = new() { ApplicationAssembly = typeof(who_succeeds_a_leaving_leader).Assembly };
    private readonly INodeAgentPersistence _persistence = Substitute.For<INodeAgentPersistence>();
    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private readonly NodeAgentController _controller;

    public who_succeeds_a_leaving_leader()
    {
        _options.Transports.NodeControlEndpoint = new FakeEndpoint("fake://self".ToUri(), EndpointRole.System);
        _options.Durability.DurabilityAgentEnabled = false;

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(_options);
        runtime.DurabilitySettings.Returns(_options.Durability);
        runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        _persistence.MarkHealthCheckAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(true);

        _controller = new NodeAgentController(runtime, _persistence, [], NullLogger<NodeAgentController>.Instance,
            CancellationToken.None) { TimeProvider = _clock };
    }

    private async Task lookAsync(int ownNumber, int otherNumber, bool someoneLeaves, bool stillRecordedAsLeader = false)
    {
        WolverineNode node(int number, Guid id) => new()
        {
            NodeId = id, AssignedNodeNumber = number, ControlUri = new Uri($"fake://{number}"), LastHealthCheck = _clock.GetUtcNow()
        };

        var gone = node(1, Guid.NewGuid());
        if (someoneLeaves) gone.Capabilities.AddRange(NodeAgentController.LeavingCapabilities());
        if (stillRecordedAsLeader) gone.ActiveAgents.Add(NodeAgentController.LeaderUri);

        _persistence.LoadNodeAgentStateAsync(Arg.Any<CancellationToken>()).Returns(new NodeAgentState(
            [gone, node(ownNumber, _options.UniqueNodeId), node(otherNumber, Guid.NewGuid())], new AgentRestrictions([])));

        _persistence.ClearReceivedCalls();
        await _controller.DoHealthChecksAsync();
    }

    private Task triedToLead(int times) => _persistence.Received(times).TryAttainLeadershipLockAsync(Arg.Any<CancellationToken>());

    [Fact]
    public async Task the_newest_right_away()
    {
        await lookAsync(3, 2, true);
        await triedToLead(1);
    }

    [Fact]
    public async Task an_older_one_only_when_the_newest_does_not()
    {
        await lookAsync(2, 3, true);
        await triedToLead(0);

        _clock.Advance(_options.Durability.HealthCheckPollingTime);
        await lookAsync(2, 3, true);
        await triedToLead(1);
    }

    // It lets go of the lock before the other nodes see that it no longer leads
    [Fact]
    public async Task not_an_older_one_while_the_leaving_leader_is_still_recorded_as_such()
    {
        await lookAsync(2, 3, true, stillRecordedAsLeader: true);
        await triedToLead(0);

        _clock.Advance(_options.Durability.HealthCheckPollingTime);
        await lookAsync(2, 3, true, stillRecordedAsLeader: true);
        await triedToLead(1);
    }

    [Fact]
    public async Task any_node_as_ever_when_nobody_is_leaving()
    {
        await lookAsync(2, 3, false);
        await triedToLead(1);
    }
}

file static class CommandAssertions
{
    public static IReadOnlyList<T> ShouldAllBeOfType<T>(this IEnumerable<IAgentCommand> commands)
    {
        var all = commands.ToArray();
        all.ShouldNotBeEmpty();
        all.ShouldAllBe(x => x is T);
        return all.Cast<T>().ToArray();
    }
}
