using CoreTests.Transports;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
/// GH-3987: the node-side assigned-vs-running reconciliation sweep. The assignment table is keyed one
/// row per agent, so once the two facts diverge the leader is structurally blind to it: an agent whose
/// row names this node but which is not running here reads as "assigned" forever, and a copy running
/// here whose row a peer overwrote is invisible to the grid. Only the node holding the divergence can
/// see it, by comparing its own registrations against its persisted claims on the health-check tick —
/// follower-capable, because divergence does not care who the leader is.
///
/// A mismatch must be observed for LocalAgentReconciliationThreshold consecutive ticks before it is
/// acted on, so anything legitimately in flight (a start racing its own assignment row, a stop racing
/// its row delete) clears itself without churn.
/// </summary>
public class local_agent_reconciliation_sweep
{
    private readonly WolverineOptions _options;
    private readonly INodeAgentPersistence _persistence = Substitute.For<INodeAgentPersistence>();
    private readonly NodeAgentController _controller;
    private readonly FakeAgentFamily _family = new("test-family");
    private readonly IWolverineRuntime _runtime = Substitute.For<IWolverineRuntime>();

    public local_agent_reconciliation_sweep()
    {
        _options = new WolverineOptions
        {
            ApplicationAssembly = GetType().Assembly
        };
        _options.Transports.NodeControlEndpoint = new FakeEndpoint("fake://self".ToUri(), EndpointRole.System);
        _options.Durability.DurabilityAgentEnabled = false;

        var runtime = _runtime;
        runtime.Options.Returns(_options);
        runtime.DurabilitySettings.Returns(_options.Durability);
        runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        // The sweep must not depend on leadership, so this node stays a follower throughout.
        _persistence.HasLeadershipLockAsync(Arg.Any<CancellationToken>()).Returns(false);
        _persistence.TryAttainLeadershipLockAsync(Arg.Any<CancellationToken>()).Returns(false);

        // The node's own row is there, so no heartbeat re-registers it and every claim here is the sweep's
        _persistence.MarkHealthCheckAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(true);

        _controller = new NodeAgentController(
            runtime,
            _persistence,
            [_family],
            NullLogger<NodeAgentController>.Instance,
            CancellationToken.None);
    }

    private WolverineNode Row(Guid nodeId, int number, params Uri[] activeAgents)
    {
        var node = new WolverineNode
        {
            NodeId = nodeId,
            AssignedNodeNumber = number,
            ControlUri = new Uri("fake://node" + number)
        };
        node.ActiveAgents.AddRange(activeAgents);
        return node;
    }

    private WolverineNode Self(params Uri[] activeAgents)
        => Row(_options.UniqueNodeId, _options.Durability.AssignedNodeNumber, activeAgents);

    private void ClusterIs(params WolverineNode[] nodes) => ClusterIs(new AgentRestrictions(), nodes);

    private void ClusterIs(AgentRestrictions restrictions, params WolverineNode[] nodes)
    {
        foreach (var node in nodes)
        {
            node.LastHealthCheck = DateTimeOffset.UtcNow;
        }

        _persistence.LoadNodeAgentStateAsync(Arg.Any<CancellationToken>())
            .Returns(new NodeAgentState(nodes, restrictions));
    }

    private async Task tick(int times = 1)
    {
        for (var i = 0; i < times; i++)
        {
            await _controller.DoHealthChecksAsync();
        }
    }

    [Fact]
    public async Task starts_an_agent_that_is_durably_assigned_here_but_not_running()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        // The GH-3987 wedge: the row says this node owns the agent, but nothing is running. The leader
        // reads this as converged forever; only this node can notice.
        ClusterIs(Self(uri));

        await tick(2);
        agent.StartCount.ShouldBe(0);

        await tick();
        agent.StartCount.ShouldBe(1);
    }

    [Fact]
    public async Task stops_a_local_copy_whose_durable_assignment_belongs_to_another_live_node()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        await _controller.StartAgentAsync(uri);
        agent.StartCount.ShouldBe(1);

        // The leadership-handover duplicate: this copy started here, but the one-row-per-agent table
        // now names a peer (last writer wins), so this copy is an orphan nothing else will ever stop.
        var owner = Row(Guid.NewGuid(), 2, uri);
        ClusterIs(Self(), owner);

        await tick(2);
        agent.StopCount.ShouldBe(0);

        await tick();
        agent.StopCount.ShouldBe(1);

        // GH-4407: and the owner's row goes nowhere. A stop that took it along -- on a store whose delete was
        // not owner-scoped -- made the leader read the agent as unassigned and place it again.
        await _persistence.DidNotReceive()
            .RemoveAssignmentAsync(Arg.Any<Guid>(), uri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task reclaims_the_row_for_a_local_copy_no_row_accounts_for_instead_of_stopping_it()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        await _controller.StartAgentAsync(uri);
        _persistence.ClearReceivedCalls();
        _persistence.TryClaimAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>())
            .Returns(true);

        // The row vanished entirely (peer ejection cascade). Nobody else claims the agent, so the
        // running copy is the one true copy: restore the claim, never stop the work.
        ClusterIs(Self(), Row(Guid.NewGuid(), 2));

        await tick(3);

        agent.StopCount.ShouldBe(0);

        // GH-4407: through the claim-if-absent path, never the last-writer-wins upsert
        await _persistence.Received()
            .TryClaimAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>());
        await _persistence.DidNotReceive()
            .AddAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task leaves_the_row_to_a_peer_that_claimed_it_first()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        await _controller.StartAgentAsync(uri);
        _persistence.ClearReceivedCalls();

        // GH-4407: the snapshot showed no row anywhere, but a peer claimed the agent before this node's
        // restore landed. The claim reports the loss rather than overwriting the peer's row.
        _persistence.TryClaimAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>())
            .Returns(false);
        ClusterIs(Self(), Row(Guid.NewGuid(), 2));

        await tick(3);

        agent.StopCount.ShouldBe(0);
        await _persistence.DidNotReceive()
            .AddAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task never_starts_an_agent_again_while_its_first_start_is_still_in_flight()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);
        agent.StartGate = new TaskCompletionSource();

        // GH-4407: an agent is registered only once its start completes, so for the whole of a slow start
        // the row says "here" and nothing is running. That is a start in flight, not a wedge.
        var inFlight = _controller.StartAgentAsync(uri);
        ClusterIs(Self(uri));

        await tick(5);
        agent.StartCount.ShouldBe(1);

        agent.StartGate.SetResult();
        await inFlight;
        agent.StartCount.ShouldBe(1);
    }

    [Fact]
    public async Task caps_the_actions_taken_per_tick_and_works_through_the_rest_on_later_ticks()
    {
        _options.Durability.MaxLocalAgentReconciliationsPerTick = 1;

        var agents = new[] { "one", "two", "three" }
            .Select(x => _family.Add(new Uri($"test-family://{x}")))
            .ToArray();

        ClusterIs(Self(agents.Select(x => x.Uri).ToArray()));

        await tick(3);
        agents.Count(x => x.StartCount == 1).ShouldBe(1);

        await tick();
        agents.Count(x => x.StartCount == 1).ShouldBe(2);

        await tick();
        agents.ShouldAllBe(x => x.StartCount == 1);
    }

    [Fact]
    public async Task a_transient_mismatch_that_heals_on_its_own_is_never_acted_on()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        // Two ticks of mismatch — one short of the threshold...
        ClusterIs(Self(uri));
        await tick(2);

        // ...then the divergence heals on its own (the in-flight start this row belonged to landed on
        // a peer and the row moved on). The streak must reset, not resume.
        ClusterIs(Self(), Row(Guid.NewGuid(), 2, uri));
        await tick();

        ClusterIs(Self(uri));
        await tick(2);

        agent.StartCount.ShouldBe(0);
    }

    [Fact]
    public async Task the_sweep_is_off_when_the_threshold_is_zero()
    {
        _options.Durability.LocalAgentReconciliationThreshold = 0;

        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        ClusterIs(Self(uri));
        await tick(5);

        agent.StartCount.ShouldBe(0);
    }

    [Fact]
    public async Task never_acts_on_the_synthetic_self_row_injected_for_a_lagging_snapshot()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        await _controller.StartAgentAsync(uri);
        _persistence.ClearReceivedCalls();

        // The snapshot omits this node entirely (read-after-write lag), so the health check injects a
        // synthetic self whose ActiveAgents is EMPTY — a deterministic fiction the consecutive-tick
        // threshold cannot filter. A peer's row claims the agent in that same stale snapshot: acting on
        // it would stop the legitimate local copy. The sweep must sit these ticks out entirely.
        ClusterIs(Row(Guid.NewGuid(), 2, uri));
        await tick(5);
        agent.StopCount.ShouldBe(0);

        // Nor may the inverse branch fire: with no claimant anywhere in the stale snapshot, acting
        // would re-claim the row over whatever a peer wrote after the snapshot was taken.
        ClusterIs(Row(Guid.NewGuid(), 2));
        await tick(5);
        await _persistence.DidNotReceive()
            .AddAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>());
        await _persistence.DidNotReceive()
            .TryClaimAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task resumes_reconciling_once_the_persisted_self_row_is_visible_again()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        // Lagging ticks first: the snapshot omits self, so nothing is observed or acted on...
        ClusterIs(Row(Guid.NewGuid(), 2, uri));
        await tick(5);
        agent.StartCount.ShouldBe(0);

        // ...then the persisted row comes back showing the real divergence (assigned here, not
        // running), and the sweep proceeds on its normal threshold from genuine observations.
        ClusterIs(Self(uri), Row(Guid.NewGuid(), 2));
        await tick(3);
        agent.StartCount.ShouldBe(1);
    }

    [Fact]
    public async Task a_paused_agent_is_not_dragged_back_by_its_own_stale_row()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        // An operator's pause outranks the row: the assignment row survives a pause on purpose (the
        // node still owns the agent), so the sweep must not read "assigned but not running" from it.
        var paused = new AgentRestrictions([
            new AgentRestriction(Guid.NewGuid(), uri, AgentRestrictionType.Paused, 0)
        ]);
        ClusterIs(paused, Self(uri));

        await tick(5);

        agent.StartCount.ShouldBe(0);
    }

    // GH-6892: what a node answers when asked which of the named agents it runs
    private void NodeReportsRunning(WolverineNode node, params Uri[] running)
    {
        _runtime.Agents
            .InvokeAsync<AgentPresenceReport>(Arg.Is<NodeDestination>(x => x.NodeId == node.NodeId),
                Arg.Any<IAgentCommand>(), Arg.Any<TimeSpan?>())
            .Returns(new AgentPresenceReport(running));
    }

    [Fact]
    public async Task moves_the_claim_to_a_running_local_copy_when_the_owner_is_not_running_it()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        await _controller.StartAgentAsync(uri);
        _persistence.ClearReceivedCalls();

        // GH-6892: the owner's copy stopped on ProgressionOutOfOrder. It stays registered there and keeps the row,
        // but it is not running, so the owner answers that it does not run the agent. Stopping this copy -- the
        // only one running -- would leave the shard running nowhere, and nothing would restart it.
        var owner = Row(Guid.NewGuid(), 2, uri);
        ClusterIs(Self(), owner);
        NodeReportsRunning(owner);

        await tick(3);

        agent.StopCount.ShouldBe(0);
        _controller.Agents.ContainsKey(uri).ShouldBeTrue();

        // The row comes here instead, and the owner's own sweep then stops its dead copy
        await _persistence.Received()
            .AddAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task still_stops_the_local_copy_when_the_owner_runs_the_agent_too()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        await _controller.StartAgentAsync(uri);
        _persistence.ClearReceivedCalls();

        // GH-6892: both copies are live, so the row's owner keeps it and this copy goes, exactly as before
        var owner = Row(Guid.NewGuid(), 2, uri);
        ClusterIs(Self(), owner);
        NodeReportsRunning(owner, uri);

        await tick(3);

        agent.StopCount.ShouldBe(1);
        agent.StartCount.ShouldBe(1);
        await _persistence.DidNotReceive()
            .AddAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>());
        await _persistence.DidNotReceive()
            .RemoveAssignmentAsync(Arg.Any<Guid>(), uri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task the_dead_copy_is_stopped_once_the_claim_has_moved_to_the_running_copy()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.AddSubscription(uri);

        await _controller.StartAgentAsync(uri);
        agent.SimulateProgressionOutOfOrder();
        _persistence.ClearReceivedCalls();

        // GH-6892: the other half. This node's copy is the dead one, and the running copy on the peer has taken the
        // row, so this copy is running-but-unclaimed residue. It goes, and nothing here restarts it.
        var peer = Row(Guid.NewGuid(), 2, uri);
        ClusterIs(Self(), peer);
        NodeReportsRunning(peer, uri);

        await tick(5);

        agent.StopCount.ShouldBe(1);
        agent.StartCount.ShouldBe(1);
        _controller.Agents.ContainsKey(uri).ShouldBeFalse();
        await _persistence.DidNotReceive()
            .AddAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task restarts_a_shard_stopped_on_progression_out_of_order_once_no_other_node_runs_it()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.AddSubscription(uri);

        await _controller.StartAgentAsync(uri);

        // GH-6892: the second copy that made this shard fail is gone -- a sweep stopped it, or its process went
        // away. This node still owns the row, so the leader sends nothing, and the GH-3638 refusal to restart a
        // ProgressionOutOfOrder shard outlives the copy it was protecting against. Every live peer says it is not
        // running the agent, so there is exactly one copy left to bring back.
        var peer = Row(Guid.NewGuid(), 2);
        ClusterIs(Self(uri), peer);
        NodeReportsRunning(peer);

        agent.SimulateProgressionOutOfOrder();
        await tick();

        agent.StartCount.ShouldBe(2);
        agent.Status.ShouldBe(AgentStatus.Running);
        _controller.Agents.ContainsKey(uri).ShouldBeTrue();
    }

    [Fact]
    public async Task restarts_a_shard_that_keeps_stopping_on_progression_out_of_order_only_a_bounded_number_of_times()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.AddSubscription(uri);

        await _controller.StartAgentAsync(uri);

        var peer = Row(Guid.NewGuid(), 2);
        ClusterIs(Self(uri), peer);
        NodeReportsRunning(peer);

        // GH-6892: something this cluster cannot see keeps a second copy going -- a process outside the node table,
        // say. Each restart fails the same way, so the budget runs out instead of looping.
        for (var i = 0; i < 8; i++)
        {
            agent.SimulateProgressionOutOfOrder();
            await tick();
        }

        agent.StartCount.ShouldBe(1 + 3);
    }

    [Fact]
    public async Task does_not_restart_a_shard_stopped_on_progression_out_of_order_while_another_node_runs_it()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.AddSubscription(uri);

        await _controller.StartAgentAsync(uri);

        // GH-6892: both copies live. The peer's copy runs, so restarting this one would only bring the conflict back.
        var peer = Row(Guid.NewGuid(), 2);
        ClusterIs(Self(uri), peer);
        NodeReportsRunning(peer, uri);

        agent.SimulateProgressionOutOfOrder();
        await tick(5);

        agent.StartCount.ShouldBe(1);
    }

    [Fact]
    public async Task does_not_restart_a_shard_stopped_on_progression_out_of_order_while_another_node_is_starting_it()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.AddSubscription(uri);
        await _controller.StartAgentAsync(uri);

        // This node was frozen for long enough to be ejected, and the shard went on elsewhere, so its own copy stops on
        // ProgressionOutOfOrder when it wakes up. The node that had the shard is gone too by then, and the leader has just
        // sent it to a third. That one has no row yet, so this node gets its old claim back
        _persistence.MarkHealthCheckAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(false, true);
        _persistence.TryClaimAssignmentAsync(Arg.Any<Guid>(), uri, Arg.Any<CancellationToken>()).Returns(true);
        agent.SimulateProgressionOutOfOrder();

        var peer = Row(Guid.NewGuid(), 3);
        ClusterIs(Self(uri), peer);
        nodeReports(peer, new AgentPresenceReport([]) { Starting = [uri] });

        await tick();
        agent.StartCount.ShouldBe(1);

        // Nothing came of it there, so this is the only copy after all
        nodeReports(peer, new AgentPresenceReport([]) { Starting = [] });
        await tick();
        agent.StartCount.ShouldBe(2);
    }

    private void nodeReports(WolverineNode node, AgentPresenceReport report)
    {
        _runtime.Agents
            .InvokeAsync<AgentPresenceReport>(Arg.Is<NodeDestination>(x => x.NodeId == node.NodeId),
                Arg.Any<IAgentCommand>(), Arg.Any<TimeSpan?>())
            .Returns(report);
    }

    [Fact]
    public async Task asks_a_node_that_was_only_silent_because_the_database_was_away()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.AddSubscription(uri);
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        _controller.TimeProvider = clock;

        await _controller.StartAgentAsync(uri);

        // GH-7104: the peer runs the other copy, and could not write its heartbeat for as long as this node could not
        var peer = Row(Guid.NewGuid(), 2);
        ClusterIs(Self(uri), peer);
        NodeReportsRunning(peer, uri);
        agent.SimulateProgressionOutOfOrder();
        clock.Advance(3.Minutes());

        await tick();

        agent.StartCount.ShouldBe(1);
    }

    [Fact]
    public async Task does_not_restart_a_shard_stopped_on_progression_out_of_order_when_a_peer_does_not_answer()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.AddSubscription(uri);

        await _controller.StartAgentAsync(uri);

        // GH-6892: a peer that does not answer could be running it, so this is no evidence of a single copy
        ClusterIs(Self(uri), Row(Guid.NewGuid(), 2));

        agent.SimulateProgressionOutOfOrder();
        await tick(5);

        agent.StartCount.ShouldBe(1);
    }

    // GH-7011: what a peer over database control messaging looks like from here. It is alive and answers every
    // presence query, but a quiet control queue is polled every five seconds at each end, so the answer can take
    // most of ten seconds to come back. A reply window shorter than that round trip times out every time.
    private void NodeAnswersOverAPolledControlEndpoint(WolverineNode node, params Uri[] running)
    {
        _options.Transports.NodeControlEndpoint = new PolledControlEndpoint(5.Seconds());

        _runtime.Agents
            .InvokeAsync<AgentPresenceReport>(Arg.Is<NodeDestination>(x => x.NodeId == node.NodeId),
                Arg.Any<IAgentCommand>(), Arg.Any<TimeSpan?>())
            .Returns(call =>
            {
                var window = call.ArgAt<TimeSpan?>(2) ?? 30.Seconds();
                if (window <= 10.Seconds())
                {
                    throw new TimeoutException(
                        $"Timed out waiting for expected response AgentPresenceReport after {window}");
                }

                return new AgentPresenceReport(running);
            });
    }

    [Fact]
    public async Task restarts_a_shard_stopped_on_progression_out_of_order_when_the_peer_answers_over_database_control_messaging()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.AddSubscription(uri);

        await _controller.StartAgentAsync(uri);

        // GH-7011 (marten#6056): the peer is not running the shard and says so, but its answer travels over a
        // polled control endpoint. With a five second reply window the query timed out on every tick, so the shard
        // stayed stopped for good.
        var peer = Row(Guid.NewGuid(), 2);
        ClusterIs(Self(uri), peer);
        NodeAnswersOverAPolledControlEndpoint(peer);

        agent.SimulateProgressionOutOfOrder();
        await tick();

        agent.StartCount.ShouldBe(2);
        agent.Status.ShouldBe(AgentStatus.Running);
    }

    [Fact]
    public async Task moves_the_claim_to_a_running_local_copy_when_the_owner_answers_over_database_control_messaging()
    {
        var uri = new Uri("test-family://one");
        var agent = _family.Add(uri);

        await _controller.StartAgentAsync(uri);
        _persistence.ClearReceivedCalls();

        // GH-7011: the other half of GH-6892 over database control messaging. The owner's copy stopped on
        // ProgressionOutOfOrder; it answers that it does not run the agent, but slower than five seconds. Treating
        // that as no answer stopped the only running copy.
        var owner = Row(Guid.NewGuid(), 2, uri);
        ClusterIs(Self(), owner);
        NodeAnswersOverAPolledControlEndpoint(owner);

        await tick(3);

        agent.StopCount.ShouldBe(0);
        await _persistence.Received()
            .AddAssignmentAsync(_options.UniqueNodeId, uri, Arg.Any<CancellationToken>());
    }

    [Fact]
    public void presence_queries_allow_for_a_poll_delay_at_both_ends()
    {
        // GH-7011: both poll delays plus room for the work at each end, and never under the five seconds GH-6892 chose
        NodeAgentController.PresenceQueryTimeoutFor(new PolledControlEndpoint(5.Seconds())).ShouldBe(12.Seconds());
        NodeAgentController.PresenceQueryTimeoutFor(new PolledControlEndpoint(1.Seconds())).ShouldBe(5.Seconds());
        NodeAgentController.PresenceQueryTimeoutFor(new FakeEndpoint("fake://tcp".ToUri(), EndpointRole.System))
            .ShouldBe(5.Seconds());
        NodeAgentController.PresenceQueryTimeoutFor(null).ShouldBe(5.Seconds());
    }

    private class PolledControlEndpoint : FakeEndpoint, Wolverine.Transports.IPolledControlEndpoint
    {
        public PolledControlEndpoint(TimeSpan maximumPollDelay) : base("fake://polled-control".ToUri(), EndpointRole.System)
        {
            MaximumPollDelay = maximumPollDelay;
        }

        public TimeSpan MaximumPollDelay { get; }
    }

    private class FakeAgentFamily : IAgentFamily
    {
        private readonly Dictionary<Uri, IAgent> _agents = new();

        public FakeAgentFamily(string scheme)
        {
            Scheme = scheme;
        }

        public FakeAgent Add(Uri uri)
        {
            var agent = new FakeAgent(uri);
            _agents[uri] = agent;
            return agent;
        }

        public FakeSubscriptionAgent AddSubscription(Uri uri)
        {
            var agent = new FakeSubscriptionAgent(uri);
            _agents[uri] = agent;
            return agent;
        }

        public string Scheme { get; }

        public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync()
            => ValueTask.FromResult<IReadOnlyList<Uri>>(_agents.Keys.ToList());

        public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
            => ValueTask.FromResult<IAgent>(_agents[uri]);

        public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync()
            => ValueTask.FromResult<IReadOnlyList<Uri>>(_agents.Keys.ToList());

        public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments) => ValueTask.CompletedTask;
    }

    private class FakeAgent : IAgent
    {
        public FakeAgent(Uri uri) => Uri = uri;

        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        // When set, StartAsync does not complete until the test releases it -- a slow start in flight
        public TaskCompletionSource? StartGate { get; set; }

        public Uri Uri { get; }
        public AgentStatus Status { get; private set; } = AgentStatus.Stopped;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            StartCount++;
            Status = AgentStatus.Running;
            return StartGate?.Task ?? Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopCount++;
            Status = AgentStatus.Stopped;
            return Task.CompletedTask;
        }
    }

    /// <summary>
    /// GH-6892: an event-subscription shard the daemon can stop on ProgressionOutOfOrder. Like a real shard it stays
    /// registered and keeps its row when that happens, and reads Stopped, so a presence query does not count it.
    /// </summary>
    private class FakeSubscriptionAgent : IEventSubscriptionAgent
    {
        public FakeSubscriptionAgent(Uri uri) => Uri = uri;

        public int StartCount { get; private set; }
        public int StopCount { get; private set; }

        public Uri Uri { get; }
        public AgentStatus Status { get; private set; } = AgentStatus.Stopped;
        public ShardFailure? Failure { get; private set; }

        public void SimulateProgressionOutOfOrder()
        {
            Status = AgentStatus.Stopped;
            Failure = new ShardFailure
            {
                Category = ShardFailureCategory.ProgressionOutOfOrder,
                ExceptionType = "JasperFx.Events.Daemon.ProgressionProgressOutOfOrderException",
                RootExceptionType = "JasperFx.Events.Daemon.ProgressionProgressOutOfOrderException",
                Message = "Progression for the shard is out of order",
                Detail = "JasperFx.Events.Daemon.ProgressionProgressOutOfOrderException: ...",

                // Long enough ago that the restart's settling wait has passed
                OccurredAt = DateTimeOffset.UtcNow.AddHours(-1)
            };
        }

        public Task StartAsync(CancellationToken cancellationToken)
        {
            StartCount++;
            Status = AgentStatus.Running;
            Failure = null;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            StopCount++;
            Status = AgentStatus.Stopped;
            return Task.CompletedTask;
        }

        public Task RebuildAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
