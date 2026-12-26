using System.Text.RegularExpressions;
using Bobcat;
using Bobcat.Engine;
using CoreTests.Runtime.Agents.Workloads;
using CoreTests.Transports;
using JasperFx.Core;
using JasperFx.Events;
using NSubstitute;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace CoreTests.Runtime.Agents.VersionPause;

/// <summary>
///     The vocabulary of the version-wide pause specifications: a cluster whose event store runs the Trips projection
///     in several tenant databases, an operator who pauses or resumes one version of it everywhere, and the leader's real
///     <see cref="NodeAgentController.EvaluateAssignmentsAsync" /> deciding what runs.
/// </summary>
/// <remarks>
///     <para>
///         What is real: the restriction write an operator's pause goes through
///         (<see cref="AgentRestrictionPatternCompatibility.MergeAndPersistAsync" />, the storage half of
///         <c>ApplyRestrictionsAsync</c> and of the <c>agents</c> command), the leader's evaluation and its assignment
///         grid, and the capabilities every node advertises (<see cref="NodeAgentController.BuildCapabilities" />). What
///         is simulated: the node table and restriction rows live in memory, the projection family is a stand-in that
///         distributes the way the real one does, and an agent starts wherever the leader put it.
///     </para>
///     <para>
///         Nodes are written the way a person describes a rolling upgrade: <c>1 (7.5)</c> for a node that understands
///         version-wide pauses, <c>2 (7.4)</c> for one that predates them. A 7.4 node publishes no
///         <see cref="NodeAgentController.PatternRestrictionsCapabilityUri" />, and when it leads it reads the
///         restrictions with no pattern grammar at all (<see cref="AgentRestrictions.AsReadByOlderNodes" />), which is
///         exactly how the older code reads a pattern row: an exact restriction for a URI no agent has.
///     </para>
/// </remarks>
public sealed class VersionPauseCluster
{
    public static readonly EventStoreIdentity Store = new("main", "marten");
    public const string Projection = "Trips";

    private readonly List<SimulatedNode> _nodes = [];
    private readonly List<AgentRestriction> _rows = [];
    private readonly List<string> _databases = [];
    private readonly List<uint> _versions = [];
    private readonly WorkloadCluster.HarnessFamily _projections;
    private readonly INodeAgentPersistence _persistence = Substitute.For<INodeAgentPersistence>();
    private readonly Dictionary<int, NodeAgentController> _controllers = new();
    private int? _leader;

    public VersionPauseCluster()
    {
        _projections = new WorkloadCluster.StaticHarnessFamily(EventSubscriptionAgentFamily.SchemeName,
            NodeWorkloads.Projections, (g, s) => g.DistributeEvenlyWithBlueGreenSemantics(s));

        // The node table and the restriction rows, with the semantics every provider has: a row is keyed by its id,
        // a None row deletes it
        _persistence.LoadNodeAgentStateAsync(Arg.Any<CancellationToken>())
            .Returns(_ => Task.FromResult(new NodeAgentState(nodeTable(), new AgentRestrictions(_rows.ToArray()))));
        _persistence.PersistAgentRestrictionsAsync(Arg.Any<IReadOnlyList<AgentRestriction>>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                foreach (var change in call.Arg<IReadOnlyList<AgentRestriction>>())
                {
                    _rows.RemoveAll(x => x.Id == change.Id);
                    if (change.Type != AgentRestrictionType.None) _rows.Add(change);
                }

                return Task.CompletedTask;
            });
    }

    public static Uri AgentIn(string database, uint version)
        => new($"event-subscriptions://marten/main/localhost.{database}/trips/all{(version > 1 ? $"/v{version}" : "")}");

    public static Uri PatternFor(uint version)
        => EventSubscriptionAgentFamily.VersionPatternUriFor(Store, Projection, "All", version);

    public AgentCommands LastCommands { get; private set; } = AgentCommands.Empty;

    // -------------------------------------------------------------------------------------------------------------
    // The cluster

    /// <param name="nodes">e.g. "1 (7.5), 2 (7.4)"</param>
    [Given("nodes {nodes}")]
    public void Nodes(string nodes)
    {
        foreach (Match match in Regex.Matches(nodes, @"(\d+) \(([^)]*)\)"))
        {
            _nodes.Add(new SimulatedNode(int.Parse(match.Groups[1].Value), match.Groups[2].Value.Trim()));
        }
    }

    [Given("node {node} leads")]
    public void NodeLeads(int node)
    {
        nodeNumbered(node);
        _leader = node;
    }

    [Given("versions {versions} of the Trips projection run in tenant databases {databases}")]
    public void VersionsRunInDatabases(string versions, string databases)
    {
        foreach (var version in versions.Split(',').Select(x => uint.Parse(x.Trim())))
        {
            _versions.Add(version);
        }

        foreach (var database in databases.Split(',').Select(x => x.Trim()))
        {
            addDatabase(database);
        }
    }

    [Given("an operator has paused {agent} on its own")]
    public void AnOperatorPausedOneAgent(string agent)
    {
        _rows.Add(new AgentRestriction(Guid.NewGuid(), new Uri(agent), AgentRestrictionType.Paused, 0));
    }

    // -------------------------------------------------------------------------------------------------------------
    // What happens

    /// <summary>
    ///     The operator's pause, through the restriction write <c>ApplyRestrictionsAsync</c> runs on
    ///     <paramref name="node" />. Only a 7.5 node has this API.
    /// </summary>
    [When("an operator pauses version {version} of the Trips projection through node {node}")]
    public Task AnOperatorPausesTheVersion(int version, int node)
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PauseAgent(PatternFor((uint)version));
        return writeThroughAsync(node, restrictions);
    }

    [When("an operator resumes version {version} of the Trips projection through node {node}")]
    public Task AnOperatorResumesTheVersion(int version, int node)
    {
        var restrictions = new AgentRestrictions(
            [new AgentRestriction(Guid.NewGuid(), PatternFor((uint)version), AgentRestrictionType.None, 0)]);
        return writeThroughAsync(node, restrictions);
    }

    /// <summary>A tenant database added at runtime: every version of the projection now has an agent in it too.</summary>
    [When("tenant database {database} is added")]
    public void ATenantDatabaseIsAdded(string database)
    {
        addDatabase(database);
    }

    /// <summary>
    ///     One assignment evaluation by the leader, reading the restrictions from storage the way its version of
    ///     Wolverine reads them, after which every agent runs where the leader put it.
    /// </summary>
    [When("the leader evaluates the assignments")]
    public async Task TheLeaderEvaluates()
    {
        var leader = leaderNode();
        foreach (var node in _nodes) node.IsLeader = node == leader;

        var controller = buildController(leader);
        var (snapshot, restrictions) = await _persistence.LoadNodeAgentStateAsync(CancellationToken.None);
        if (!leader.UnderstandsPatterns)
        {
            restrictions = restrictions.AsReadByOlderNodes();
        }

        LastCommands = await controller.EvaluateAssignmentsAsync(snapshot, restrictions);

        var grid = controller.LastAssignments!;
        foreach (var node in _nodes)
        {
            node.Running.Clear();
            node.Running.AddRange(grid.Nodes.Single(x => x.NodeId == node.Id).Agents.Select(x => x.Uri)
                .Where(x => x != NodeAgentController.LeaderUri));
        }

        SpecLog.Write($"node {leader.Number} ({leader.Version}) led; {LastCommands.Count} command(s)");
        foreach (var node in _nodes)
        {
            SpecLog.Write(
                $"node {node.Number} runs {(node.Running.Count == 0 ? "nothing" : node.Running.Select(x => x.ToString()).Join(", "))}");
        }
    }

    [When("node {node} leaves")]
    public void NodeLeaves(int node)
    {
        _nodes.Remove(nodeNumbered(node));
        if (_leader == node) _leader = null;
    }

    // -------------------------------------------------------------------------------------------------------------
    // What the cluster does

    [Then("no agent of version {version} runs anywhere")]
    public void NoAgentOfTheVersionRuns(int version)
    {
        var running = _databases.Select(x => AgentIn(x, (uint)version)).Where(isRunning).Select(x => x.ToString())
            .ToArray();
        SpecAssert.Check($"agents of version {version} running", running.Length == 0 ? "none" : running.Join(", "),
            "none");
    }

    [Then("every agent of version {version} runs exactly once")]
    public void EveryAgentOfTheVersionRunsOnce(int version)
    {
        foreach (var database in _databases)
        {
            var agent = AgentIn(database, (uint)version);
            SpecAssert.Check($"copies of {agent} running", _nodes.Count(x => x.Running.Contains(agent)), 1);
        }
    }

    [Then("{agent} runs nowhere")]
    public void AgentRunsNowhere(string agent)
    {
        SpecAssert.Check(agent, whereRuns(new Uri(agent)), "no node");
    }

    [Then("{agent} runs on one node")]
    public void AgentRunsOnOneNode(string agent)
    {
        var uri = new Uri(agent);
        SpecAssert.Check($"copies of {agent} running", _nodes.Count(x => x.Running.Contains(uri)), 1);
    }

    /// <summary>
    ///     The exact rows written for nodes that predate version-wide pauses: recognised by
    ///     <see cref="AgentRestrictions.CompatibilityIdFor" />.
    /// </summary>
    [Then("storage holds {count} exact pause(s) written for older nodes")]
    public void StorageHoldsCompatibilityRows(int count)
    {
        var written = _rows.Count(row => _versions.Any(v => row.Id == AgentRestrictions.CompatibilityIdFor(PatternFor(v), row.AgentUri)));
        SpecAssert.Check("exact pauses written for older nodes", written, count);
    }

    [Then("storage holds no version-wide pause")]
    public void StorageHoldsNoPattern()
    {
        var patterns = _rows.Where(x => EventSubscriptionAgentFamily.IsVersionPattern(x.AgentUri))
            .Select(x => x.AgentUri.ToString()).ToArray();
        SpecAssert.Check("version-wide pauses", patterns.Length == 0 ? "none" : patterns.Join(", "), "none");
    }

    // -------------------------------------------------------------------------------------------------------------
    // Plumbing

    private void addDatabase(string database)
    {
        _databases.Add(database);
        foreach (var version in _versions)
        {
            _projections.Agents.Add(AgentIn(database, version));
        }
    }

    private async Task writeThroughAsync(int node, AgentRestrictions restrictions)
    {
        var subject = nodeNumbered(node);
        if (!subject.UnderstandsPatterns)
        {
            throw new SpecCriticalException($"node {node} runs {subject.Version}, which has no version-wide pause to call");
        }

        var controller = buildController(subject);
        var write = await AgentRestrictionPatternCompatibility.MergeAndPersistAsync(_persistence, restrictions,
            controller.UseFamilyPatterns, await controller.CurrentAgentsOfPatternFamiliesAsync(), null,
            CancellationToken.None);

        SpecLog.Write($"{write.Changes.Count} restriction row(s) written");
        if (write.Compatibility.NodesWithoutPatternSupport.Count > 0)
        {
            SpecLog.Write(
                $"node(s) {write.Compatibility.NodesWithoutPatternSupport.Select(x => x.ToString()).Join(", ")} predate version-wide pauses: {write.Compatibility.CompatibilityRowsAdded} exact pause(s) added, {write.Compatibility.CompatibilityRowsRemoved} removed");
        }
    }

    private IReadOnlyList<WolverineNode> nodeTable() => _nodes.Select(x => x.ToWolverineNode(this)).ToList();

    private bool isRunning(Uri agent) => _nodes.Any(x => x.Running.Contains(agent));

    private string whereRuns(Uri agent)
    {
        var runners = _nodes.Where(x => x.Running.Contains(agent)).Select(x => $"node {x.Number}").ToArray();
        return runners.Length == 0 ? "no node" : runners.Join(", ");
    }

    private SimulatedNode nodeNumbered(int number) =>
        _nodes.SingleOrDefault(x => x.Number == number)
        ?? throw new SpecCriticalException(
            $"There is no node {number}; the cluster has {_nodes.Select(x => x.Number.ToString()).Join(", ")}");

    private SimulatedNode leaderNode()
        => _leader is { } chosen
            ? nodeNumbered(chosen)
            : _nodes.OrderBy(x => x.Number).FirstOrDefault()
              ?? throw new SpecCriticalException("There is no node to lead");

    // One controller per node for the life of the scenario, as in a running node
    private NodeAgentController buildController(SimulatedNode node)
        => _controllers.TryGetValue(node.Number, out var existing)
            ? existing
            : _controllers[node.Number] = newController(node);

    private NodeAgentController newController(SimulatedNode node)
    {
        var options = new WolverineOptions { ApplicationAssembly = typeof(VersionPauseCluster).Assembly };
        options.Transports.NodeControlEndpoint =
            new FakeEndpoint(new Uri($"fake://node{node.Number}"), EndpointRole.System);

        // As in WorkloadCluster: the stand-in families are the whole set
        options.Durability.Mode = DurabilityMode.Solo;
        options.Durability.DurabilityAgentEnabled = false;
        options.Durability.LeaderColdStartHoldEvaluations = 0;
        options.Durability.LeaderTakeoverHoldEvaluations = 0;

        // The controller is the node's own
        node.Id = options.UniqueNodeId;

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        runtime.DurabilitySettings.Returns(options.Durability);
        runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        return new NodeAgentController(runtime, _persistence, [_projections], new WorkloadCluster.RecordingLogger(),
            CancellationToken.None);
    }

    private sealed class SimulatedNode(int number, string version)
    {
        public int Number { get; } = number;
        public string Version { get; } = version;
        public Guid Id { get; set; } = Guid.NewGuid();
        public bool IsLeader { get; set; }
        public List<Uri> Running { get; } = [];

        public bool UnderstandsPatterns => Version switch
        {
            "7.5" => true,
            "7.4" => false,
            _ => throw new SpecCriticalException($"Unknown Wolverine version '{Version}': write 7.5 or 7.4")
        };

        public WolverineNode ToWolverineNode(VersionPauseCluster cluster)
        {
            var node = new WolverineNode
            {
                NodeId = Id,
                AssignedNodeNumber = Number,
                ControlUri = new Uri($"fake://node{Number}"),
                Description = $"Wolverine {Version}"
            };

            // What this node advertises at startup. A 7.4 node publishes no pattern-restriction marker
            var settings = new DurabilitySettings { Mode = DurabilityMode.Balanced };
            var capabilities = NodeAgentController.BuildCapabilities(settings,
                [(cluster._projections, (IReadOnlyList<Uri>)cluster._projections.Agents.ToArray())]);
            if (!UnderstandsPatterns)
            {
                capabilities.Remove(NodeAgentController.PatternRestrictionsCapabilityUri);
            }

            node.Capabilities.AddRange(capabilities);
            node.ActiveAgents.AddRange(Running);
            if (IsLeader) node.ActiveAgents.Add(NodeAgentController.LeaderUri);

            return node;
        }
    }
}
