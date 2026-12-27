using CoreTests.Transports;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     An agent is moved to a node where it does not start, and the leader then decides on the node it came from. The
///     leader used to send that as a move from the node to itself. The stop in it cleared that node's count of failed
///     starts every time, so an agent that did not start there either was never released (GH-3970) and stayed down, next
///     to a node that could run it.
/// </summary>
public class a_move_that_goes_back_to_its_source : IAsyncLifetime
{
    private static readonly Uri[] Agents = [new("fake://db1/a"), new("fake://db1/b")];

    private readonly MovingClock _clock = new();
    private readonly List<SimulatedNode> _nodes = [];
    private SimulatedNode _leader = null!;
    private SimulatedNode _second = null!;
    private SimulatedNode _third = null!;

    // Where the distribution wants the agents, of the nodes that still declare them
    private SimulatedNode[] _preference = [];

    public async ValueTask InitializeAsync()
    {
        _leader = await nodeAsync(1);
        _second = await nodeAsync(2);
        _third = await nodeAsync(3);

        foreach (var uri in Agents) await _leader.Controller.StartAgentAsync(uri);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private async Task<SimulatedNode> nodeAsync(int number)
    {
        var node = new SimulatedNode(number, _clock, distribute, () => _nodes.Select(x => x.Snapshot()).ToList());
        _nodes.Add(node);
        await node.Controller.StartLocalAgentProcessingAsync(node.Options);
        return node;
    }

    private void distribute(AssignmentGrid grid)
    {
        foreach (var agent in grid.MatchAgentsToCapableNodesFor("fake"))
        {
            var wanted = _preference.Select(x => agent.CandidateNodes.FirstOrDefault(n => n.NodeId == x.Id))
                .FirstOrDefault(x => x != null);

            if (wanted != null && agent.AssignedNode != wanted) wanted.Assign(agent);
        }
    }

    // One assignment evaluation, everything it sent carried out, and the health check of every node after it
    private async Task<AgentCommands> runAsync()
    {
        _clock.Advance(3 * _leader.Options.Durability.CheckAssignmentPeriod);
        var commands = await _leader.Controller.EvaluateAssignmentsAsync(_nodes.Select(x => x.Snapshot()).ToList(),
            new AgentRestrictions());

        foreach (var command in commands)
        {
            switch (command)
            {
                case AssignAgents assign:
                    await startAsync(assign.Destination, assign.AgentIds);
                    break;

                case ReassignAgents move:
                    foreach (var uri in move.AgentUris) await nodeFor(move.OriginalNode).Controller.StopAgentAsync(uri);
                    await startAsync(move.ActiveNode, move.AgentUris);
                    break;

                default:
                    throw new InvalidOperationException($"Unexpected {command}");
            }
        }

        foreach (var node in _nodes) await node.Controller.ReportFailedLocalAgentsAsync();

        return commands;
    }

    private SimulatedNode nodeFor(NodeDestination destination) => _nodes.Single(x => x.Id == destination.NodeId);

    private async Task startAsync(NodeDestination destination, Uri[] agentUris)
    {
        foreach (var uri in agentUris)
        {
            try
            {
                await nodeFor(destination).Controller.StartAgentAsync(uri);
            }
            catch (AgentStartingException)
            {
                // StartAgents logs it and leaves the agent out of its answer
            }
        }
    }

    [Fact]
    public async Task stops_the_agent_where_it_was_going()
    {
        _second.CanStart = false;
        _preference = [_second];
        (await runAsync()).OfType<ReassignAgents>().Single().ActiveNode.NodeId.ShouldBe(_second.Id);

        _preference = [_leader];
        var back = (await runAsync()).ShouldHaveSingleItem().ShouldBeOfType<ReassignAgents>();

        back.ActiveNode.NodeId.ShouldBe(_leader.Id);
        back.OriginalNode.NodeId.ShouldBe(_second.Id);
        _leader.Controller.AllRunningAgentUris().ShouldBe(Agents, ignoreOrder: true);
    }

    [Fact]
    public async Task an_agent_that_starts_on_neither_node_gets_to_one_that_can_run_it()
    {
        // The databases of these agents refuse the first two nodes from here on
        _leader.CanStart = false;
        _second.CanStart = false;
        _preference = [_second, _leader, _third];

        for (var i = 0; i < 12 && _third.Controller.AllRunningAgentUris().Length < Agents.Length; i++)
        {
            await runAsync();
        }

        _third.Controller.AllRunningAgentUris().ShouldBe(Agents, ignoreOrder: true);
        _nodes.Sum(x => x.Controller.AllRunningAgentUris().Length).ShouldBe(Agents.Length);
    }

    private class MovingClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }

    private class SimulatedNode
    {
        private readonly MovingClock _clock;
        private Uri[] _capabilities = Agents;

        public SimulatedNode(int number, MovingClock clock, Action<AssignmentGrid> distribute,
            Func<List<WolverineNode>> cluster)
        {
            _clock = clock;
            Number = number;

            Options = new WolverineOptions { ApplicationAssembly = GetType().Assembly };
            Options.Transports.NodeControlEndpoint = new FakeEndpoint($"fake://node{number}".ToUri(), EndpointRole.System);
            Options.Durability.DurabilityAgentEnabled = false;
            Options.Durability.AgentStartRetryAttempts = 0;
            Options.Durability.AgentReleaseCooldown = 1.Days();
            Options.Durability.Clock = clock;

            var runtime = Substitute.For<IWolverineRuntime>();
            runtime.Options.Returns(Options);
            runtime.DurabilitySettings.Returns(Options.Durability);
            runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

            var persistence = Substitute.For<INodeAgentPersistence>();
            persistence.PersistAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(number);
            persistence.MarkHealthCheckAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()).Returns(true);
            persistence.LoadNodeAgentStateAsync(Arg.Any<CancellationToken>())
                .Returns(_ => new NodeAgentState(cluster(), new AgentRestrictions([])));
            persistence
                .When(x => x.ReregisterNodeAsync(Arg.Any<WolverineNode>(), Arg.Any<CancellationToken>()))
                .Do(call => _capabilities = call.Arg<WolverineNode>().Capabilities.ToArray());

            Controller = new NodeAgentController(runtime, persistence, [new Family(this, distribute)],
                NullLogger<NodeAgentController>.Instance, CancellationToken.None);
        }

        public int Number { get; }
        public Guid Id => Options.UniqueNodeId;
        public WolverineOptions Options { get; }
        public NodeAgentController Controller { get; }
        public bool CanStart { get; set; } = true;

        public WolverineNode Snapshot()
        {
            var node = new WolverineNode
            {
                NodeId = Id, AssignedNodeNumber = Number, ControlUri = Options.Transports.NodeControlEndpoint!.Uri,
                LastHealthCheck = _clock.GetUtcNow()
            };
            node.Capabilities.AddRange(_capabilities);
            node.ActiveAgents.AddRange(Controller.AllRunningAgentUris());
            return node;
        }
    }

    private class Family(SimulatedNode node, Action<AssignmentGrid> distribute) : IStaticAgentFamily
    {
        public string Scheme => "fake";
        public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync() => new(Agents);
        public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync() => new(Agents);
        public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime) => new(new Agent(uri, node));

        public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments)
        {
            distribute(assignments);
            return ValueTask.CompletedTask;
        }
    }

    private class Agent(Uri uri, SimulatedNode node) : IAgent
    {
        public Uri Uri { get; } = uri;
        public AgentStatus Status { get; private set; } = AgentStatus.Stopped;

        public Task StartAsync(CancellationToken cancellationToken)
        {
            if (!node.CanStart) throw new InvalidOperationException("The database refuses this node");
            Status = AgentStatus.Running;
            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken)
        {
            Status = AgentStatus.Stopped;
            return Task.CompletedTask;
        }
    }
}
