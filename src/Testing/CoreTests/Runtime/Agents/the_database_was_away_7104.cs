using CoreTests.Transports;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     GH-7104. While the database is away nobody can write a heartbeat, so whoever gets through first afterwards finds
///     every other node silent for too long. The leader used to start all of their agents on itself, next to the copies
///     that were still running. Default timings throughout: a health check every ten seconds, stale after a minute.
/// </summary>
public class the_database_was_away_7104
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.Zero));
    private readonly WolverineOptions _options;
    private readonly FakeAgentFamily _family = new("fake");
    private readonly ClusterStore _store = new();
    private readonly NodeAgentController _leader;
    private readonly WolverineNode _two;
    private readonly WolverineNode _three;

    public the_database_was_away_7104()
    {
        _options = new WolverineOptions { ApplicationAssembly = GetType().Assembly };
        _options.Transports.NodeControlEndpoint = new FakeEndpoint("fake://self".ToUri(), EndpointRole.System);
        _options.Durability.DurabilityAgentEnabled = false;
        _options.Durability.Clock = _clock;
        _options.Durability.AssignedNodeNumber = 1;

        _leader = controller();
        node(1, _options.UniqueNodeId);
        _two = node(2, Guid.NewGuid(), agents(4, 8));
        _three = node(3, Guid.NewGuid(), agents(8, 12));
    }

    private NodeAgentController controller()
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(_options);
        runtime.DurabilitySettings.Returns(_options.Durability);
        runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        return new NodeAgentController(runtime, _store, [_family], NullLogger<NodeAgentController>.Instance,
            CancellationToken.None);
    }

    private Uri[] agents(int from, int to) => _family.AllAgentUris()[from..to];

    private WolverineNode node(int number, Guid id, params Uri[] running)
    {
        var node = new WolverineNode
        {
            NodeId = id, AssignedNodeNumber = number, ControlUri = new Uri($"fake://node{number}"),
            LastHealthCheck = _clock.GetUtcNow()
        };
        node.Capabilities.AddRange(_family.AllAgentUris());
        node.ActiveAgents.AddRange(running);
        _store.Nodes.Add(node);
        return node;
    }

    private void beat(params WolverineNode[] nodes)
    {
        foreach (var node in nodes) node.LastHealthCheck = _clock.GetUtcNow();
    }

    private Task<AgentCommands> checkAsync() => _leader.DoHealthChecksAsync();

    // The next health check, for which these other nodes were in time
    private Task<AgentCommands> nextCheckAsync(params WolverineNode[] alive)
    {
        _clock.Advance(10.Seconds());
        beat(alive);
        return checkAsync();
    }

    private static Uri[] placed(AgentCommands commands) => commands.SelectMany(command => command switch
    {
        AssignAgents many => many.AgentIds,
        AssignAgent one => [one.AgentUri],
        _ => throw new ShouldAssertException($"Did not expect {command}")
    }).ToArray();

    // Four agents on each of three nodes, with the first one leading and nothing left to do
    private async Task clusterIsSteadyAsync()
    {
        foreach (var uri in agents(0, 4)) await _leader.StartAgentAsync(uri);

        await checkAsync();
        (await nextCheckAsync(_two, _three)).ShouldBeEmpty();
        (await nextCheckAsync(_two, _three)).ShouldBeEmpty();
        _leader.IsLeader.ShouldBeTrue();
    }

    private async Task databaseIsAwayForAsync(TimeSpan time)
    {
        _store.IsDown = true;
        for (var passed = TimeSpan.Zero; passed < time; passed += 10.Seconds())
        {
            _clock.Advance(10.Seconds());
            await _leader.WriteHeartbeatAsync();
            await Should.ThrowAsync<TimeoutException>(checkAsync);
        }

        _store.IsDown = false;
    }

    [Fact]
    public async Task no_agent_moves_when_the_leader_is_back_first()
    {
        await clusterIsSteadyAsync();
        await databaseIsAwayForAsync(3.Minutes());

        (await checkAsync()).ShouldBeEmpty();

        (await nextCheckAsync(_two, _three)).ShouldBeEmpty();
        (await nextCheckAsync(_two, _three)).ShouldBeEmpty();
        _store.Nodes.Count.ShouldBe(3);
    }

    [Fact]
    public async Task nor_when_the_heartbeat_timer_is_what_notices_that_the_database_is_back()
    {
        await clusterIsSteadyAsync();
        await databaseIsAwayForAsync(3.Minutes());

        await _leader.WriteHeartbeatAsync();
        _clock.Advance(3.Seconds());
        await _leader.WriteHeartbeatAsync();

        (await checkAsync()).ShouldBeEmpty();
        (await nextCheckAsync(_two, _three)).ShouldBeEmpty();
    }

    [Fact]
    public async Task nor_when_the_database_stops_answering_in_the_middle_of_a_health_check()
    {
        await clusterIsSteadyAsync();

        _clock.Advance(10.Seconds());
        beat(_two, _three);
        _store.OnNextLoad = () => _clock.Advance(3.Minutes());

        (await checkAsync()).ShouldBeEmpty();
        (await nextCheckAsync(_two, _three)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_node_that_died_in_the_meantime_is_found_one_round_later()
    {
        await clusterIsSteadyAsync();
        await databaseIsAwayForAsync(3.Minutes());

        (await checkAsync()).ShouldBeEmpty();

        placed(await nextCheckAsync(_two)).ShouldBe(agents(8, 12), ignoreOrder: true);
        _store.Nodes.ShouldContain(_three);

        // Seen as gone twice, as always
        await nextCheckAsync(_two);
        _store.Nodes.ShouldNotContain(_three);
        _store.Nodes.ShouldContain(_two);
    }

    [Fact]
    public async Task a_check_that_comes_early_does_not_end_the_round()
    {
        // Another node can ask for one, see CheckAgentHealth
        await clusterIsSteadyAsync();
        await databaseIsAwayForAsync(3.Minutes());

        (await checkAsync()).ShouldBeEmpty();
        _clock.Advance(1.Seconds());
        (await checkAsync()).ShouldBeEmpty();
        _clock.Advance(8.Seconds());
        (await checkAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task the_round_starts_over_when_the_database_goes_away_again()
    {
        await clusterIsSteadyAsync();
        await databaseIsAwayForAsync(3.Minutes());
        (await checkAsync()).ShouldBeEmpty();

        await databaseIsAwayForAsync(2.Minutes());
        (await checkAsync()).ShouldBeEmpty();

        placed(await nextCheckAsync(_two)).ShouldBe(agents(8, 12), ignoreOrder: true);
    }

    [Fact]
    public async Task a_node_that_was_gone_before_the_outage_is_still_gone()
    {
        await clusterIsSteadyAsync();
        _three.LastHealthCheck = _clock.GetUtcNow().AddSeconds(-61);
        await databaseIsAwayForAsync(3.Minutes());

        placed(await checkAsync()).ShouldBe(agents(8, 12), ignoreOrder: true);
    }

    [Fact]
    public async Task a_node_that_was_leaving_is_judged_as_before()
    {
        await clusterIsSteadyAsync();
        _three.Capabilities.Clear();
        _three.Capabilities.AddRange(NodeAgentController.LeavingCapabilities());
        await databaseIsAwayForAsync(3.Minutes());

        await checkAsync();

        _leader.OrphanedByStaleNodes.ShouldBe(agents(8, 12), ignoreOrder: true);
    }

    [Fact]
    public async Task missing_a_heartbeat_or_two_is_no_gap()
    {
        await clusterIsSteadyAsync();
        _three.LastHealthCheck = _clock.GetUtcNow().AddSeconds(-35);
        await databaseIsAwayForAsync(30.Seconds());
        beat(_two);

        placed(await checkAsync()).ShouldBe(agents(8, 12), ignoreOrder: true);
    }

    [Fact]
    public async Task a_node_that_has_just_started_is_not_in_a_gap()
    {
        _three.LastHealthCheck = _clock.GetUtcNow().AddMinutes(-3);

        await checkAsync();

        _leader.OrphanedByStaleNodes.ShouldBe(agents(8, 12), ignoreOrder: true);
    }

    [Fact]
    public async Task a_leader_that_was_frozen_and_replaced_steps_down_at_once()
    {
        await clusterIsSteadyAsync();

        // Frozen itself: no attempt fails, there are none. Meanwhile node two took the lock, and node three is silent
        _clock.Advance(3.Minutes());
        beat(_two);
        _store.LockIsHeldHere = false;
        _store.LockIsFree = false;

        (await checkAsync()).ShouldBeEmpty();
        _leader.IsLeader.ShouldBeFalse();
    }

    [Fact]
    public async Task a_heartbeat_that_hung_until_the_database_was_back_is_written_again()
    {
        // A paused database fails nothing. The write that waited for it goes through with the time from before, and the
        // next one is a whole round away
        await clusterIsSteadyAsync();
        _clock.Advance(10.Seconds());
        _store.OnNextHeartbeat = () => _clock.Advance(3.Minutes());

        await _leader.WriteHeartbeatAsync();

        _store.Nodes.Single(x => x.AssignedNodeNumber == 1).LastHealthCheck.ShouldBe(_clock.GetUtcNow());
    }

    // What the nodes share, reduced to what a health check uses
    internal class ClusterStore : INodeAgentPersistence
    {
        public List<WolverineNode> Nodes { get; } = [];
        public bool IsDown { get; set; }
        public bool LockIsHeldHere { get; set; }
        public bool LockIsFree { get; set; } = true;
        public Action? OnNextLoad { get; set; }
        public Action? OnNextHeartbeat { get; set; }

        private void assertIsUp()
        {
            if (IsDown) throw new TimeoutException("The database is away");
        }

        public Task<bool> MarkHealthCheckAsync(WolverineNode node, CancellationToken cancellationToken)
        {
            assertIsUp();
            OnNextHeartbeat?.Invoke();
            OnNextHeartbeat = null;

            var row = Nodes.FirstOrDefault(x => x.NodeId == node.NodeId);
            if (row != null) row.LastHealthCheck = node.LastHealthCheck;
            return Task.FromResult(row != null);
        }

        public Task<NodeAgentState> LoadNodeAgentStateAsync(CancellationToken cancellationToken)
        {
            assertIsUp();

            // Copies, because the leader changes what it is given
            var copies = Nodes.Select(x =>
            {
                var copy = new WolverineNode
                {
                    NodeId = x.NodeId, AssignedNodeNumber = x.AssignedNodeNumber, ControlUri = x.ControlUri,
                    LastHealthCheck = x.LastHealthCheck
                };
                copy.Capabilities.AddRange(x.Capabilities);
                copy.ActiveAgents.AddRange(x.ActiveAgents);
                return copy;
            }).ToArray();

            OnNextLoad?.Invoke();
            OnNextLoad = null;
            return Task.FromResult(new NodeAgentState(copies, new AgentRestrictions()));
        }

        public Task AddAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
        {
            assertIsUp();
            foreach (var node in Nodes) node.ActiveAgents.Remove(agentUri);
            Nodes.Single(x => x.NodeId == nodeId).ActiveAgents.Add(agentUri);
            return Task.CompletedTask;
        }

        public Task<bool> TryClaimAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
        {
            assertIsUp();
            var owner = Nodes.FirstOrDefault(x => x.ActiveAgents.Contains(agentUri));
            if (owner == null) Nodes.Single(x => x.NodeId == nodeId).ActiveAgents.Add(agentUri);
            return Task.FromResult(owner == null || owner.NodeId == nodeId);
        }

        // The row and nothing else: the controller claims the agents one by one
        public Task ReregisterNodeAsync(WolverineNode node, CancellationToken cancellationToken)
        {
            assertIsUp();
            Nodes.RemoveAll(x => x.NodeId == node.NodeId);
            var row = new WolverineNode
            {
                NodeId = node.NodeId, AssignedNodeNumber = node.AssignedNodeNumber, ControlUri = node.ControlUri,
                LastHealthCheck = node.LastHealthCheck
            };
            row.Capabilities.AddRange(node.Capabilities);
            Nodes.Add(row);
            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid nodeId, int assignedNodeNumber)
        {
            assertIsUp();
            Nodes.RemoveAll(x => x.NodeId == nodeId);
            return Task.CompletedTask;
        }

        public Task<bool> HasLeadershipLockAsync(CancellationToken token) => Task.FromResult(LockIsHeldHere);

        public Task<bool> TryAttainLeadershipLockAsync(CancellationToken token)
            => Task.FromResult(LockIsHeldHere = LockIsHeldHere || LockIsFree);

        public Task ReleaseLeadershipLockAsync()
        {
            LockIsHeldHere = false;
            return Task.CompletedTask;
        }

        public Task RemoveAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
        {
            Nodes.FirstOrDefault(x => x.NodeId == nodeId)?.ActiveAgents.Remove(agentUri);
            return Task.CompletedTask;
        }

        public Task LogRecordsAsync(params NodeRecord[] records) => Task.CompletedTask;

        public Task<IReadOnlyList<WolverineNode>> LoadAllNodesAsync(CancellationToken cancellationToken)
            => Task.FromResult<IReadOnlyList<WolverineNode>>(Nodes);

        public Task ClearAllAsync(CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<int> PersistAsync(WolverineNode node, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task PersistAgentRestrictionsAsync(IReadOnlyList<AgentRestriction> restrictions, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task AssignAgentsAsync(Guid nodeId, IReadOnlyList<Uri> agents, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<WolverineNode?> LoadNodeAsync(Guid nodeId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task OverwriteHealthCheckTimeAsync(Guid nodeId, DateTimeOffset lastHeartbeatTime) => throw new NotSupportedException();
        public Task<IReadOnlyList<NodeRecord>> FetchRecentRecordsAsync(int count) => throw new NotSupportedException();
    }
}
