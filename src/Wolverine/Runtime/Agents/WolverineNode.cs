using JasperFx.Core;

namespace Wolverine.Runtime.Agents;

public class WolverineNode
{
    public string Id
    {
        get => NodeId.ToString();
        set => NodeId = Guid.Parse(value);
    }
    
    public Guid NodeId { get; set; }
    public int AssignedNodeNumber { get; set; } = 1; // Important, this can NEVER be 0
    public Uri? ControlUri { get; set; }
    public string Description { get; set; } = Environment.MachineName;

    public List<Uri> Capabilities { get; set; } = new();

    public List<Uri> ActiveAgents { get; set; } = new();

    /// <summary>
    ///     This node's self-reported load percentage (see <see cref="INodeLoadMonitor" />), refreshed
    ///     on every heartbeat. Null when the node is not advertising load, in which case the leader
    ///     treats it as always having headroom.
    /// </summary>
    public double? LoadFactor { get; set; }
    public DateTimeOffset Started { get; set; }
    // wall clock: only a node built outside For(options) keeps this default; the stores write the application's clock
    public DateTimeOffset LastHealthCheck { get; set; } = DateTimeOffset.UtcNow;
    
    /// <summary>
    ///     GH-5601. The workloads this node runs, read from the marker in its <see cref="Capabilities" />. A node
    ///     without the marker -- every 6.x node, and every node left on the default -- runs
    ///     <see cref="NodeWorkloads.All" />. A node with <see cref="NodeWorkloads.None" /> is an HTTP / publish-only
    ///     node.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public NodeWorkloads Workloads => NodeAgentController.WorkloadsOf(Capabilities);

    /// <summary>
    ///     GH-7059. The labels this node carries (<see cref="DurabilitySettings.NodeLabels" />), read from the markers in
    ///     its <see cref="Capabilities" />.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> Labels => NodeAgentController.LabelsOf(Capabilities);

    /// <summary>
    ///     GH-6925. Whether this node said it is leaving the cluster (<see cref="NodeAgentController.LeavingRoleUri" />).
    ///     It still runs, but takes no new agents, never leads, and hands over the agents it has.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsLeaving => Capabilities.Contains(NodeAgentController.LeavingRoleUri);

    public bool IsLeader()
    {
        return ActiveAgents.Contains(NodeAgentController.LeaderUri);
    }

    public static WolverineNode For(WolverineOptions options)
    {
        if (options.Durability.Mode == DurabilityMode.Balanced && options.Transports.NodeControlEndpoint == null)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "ControlEndpoint cannot be null for this usage");
        }

        return new WolverineNode
        {
            Version = options.Version!,
            NodeId = options.UniqueNodeId,
            ControlUri = options.Transports.NodeControlEndpoint?.Uri,
            // GH-6821: the application's clock, which every stale-node cutoff reads
            LastHealthCheck = options.Durability.Clock.GetUtcNow()
        };
    }

    public Version Version { get; set; } = new Version(0, 0, 0, 0);

    public void AssignAgents(IReadOnlyList<Uri> agents)
    {
        // GH-4886 follow-up: every heartbeat rebuilds this node's record with every agent it is running, and
        // this used to Fill() them one at a time -- a List.Contains scan per agent over the ones already
        // added, quadratic in the node's agent count. At thousands of per-tenant projection agents per node
        // that was seconds of CPU on every heartbeat of every node in the fleet. Same result, one set
        // lookup per agent.
        var known = ActiveAgents.ToHashSet();
        foreach (var agent in agents)
        {
            if (known.Add(agent))
            {
                ActiveAgents.Add(agent);
            }
        }
    }
}