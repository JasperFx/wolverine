using System.Text;
using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace Wolverine.Runtime.Agents;

/// <summary>
///     GH-6925. Leader side: tells a node that is leaving the cluster to hand agents over to another node, one group (a
///     shard database) after another. Issued instead of <see cref="ReassignAgents" /> when the source is leaving, which
///     its marker proves it understands.
///
///     <para>A reassignment stops a whole batch at the source, reports back, and queues the starts behind whatever else
///     the destination has to start. That is fine for a rebalance of a few agents. For a node giving away everything it
///     has, the stops run far ahead of the starts, and most agents are down for most of the move. Here the leaving node
///     does the pacing itself: it stops a group, sends its start straight to the destination, and takes the next group
///     once that one runs.</para>
/// </summary>
internal record HandOver(NodeDestination OriginalNode, NodeDestination ActiveNode, Uri[][] Groups) : IAgentCommand
{
    public Guid? DestinationNodeId => OriginalNode.NodeId;

    public Uri[] AgentUris { get; } = Groups.SelectMany(x => x).ToArray();

    public async Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        var reply = invokeAsync(runtime, AgentBatchTimeouts.ReplyWindowFor(AgentUris.Length));

        // Confirmed where it counts: running on the node that takes over. The leaving node may well be gone before it
        // could answer
        var confirmed = await AgentWorkConfirmation.AwaitAsync(runtime, ActiveNode, AgentUris, reply,
            AgentPresenceDirection.Running, cancellationToken);

        if (runtime is WolverineRuntime wolverineRuntime)
        {
            wolverineRuntime.NodeController?.ConfirmDispatched(confirmed, ActiveNode.NodeId);
        }

        if (confirmed.Length == AgentUris.Length)
        {
            runtime.Logger.LogInformation(
                "Leaving node {OriginalNode} handed {Count} agents over to node {ActiveNode}", OriginalNode.NodeId,
                confirmed.Length, ActiveNode.NodeId);
        }
        else
        {
            runtime.Logger.LogInformation(
                "Leaving node {OriginalNode} handed {ConfirmedCount} of {RequestedCount} agents over to node {ActiveNode}; the others will be re-evaluated",
                OriginalNode.NodeId, confirmed.Length, AgentUris.Length, ActiveNode.NodeId);
        }

        return AgentCommands.Empty;
    }

    private async Task<Uri[]> invokeAsync(IWolverineRuntime runtime, TimeSpan timeout)
    {
        var response = await runtime.Agents.InvokeAsync<AgentsStarted>(OriginalNode,
            new HandOverAgents(ActiveNode, Groups), timeout);
        return response?.AgentUris ?? [];
    }

    /// <summary>
    ///     The same hand-over less the agents that turned out not to need one, or null when none are left.
    /// </summary>
    public HandOver? Without(Uri[] agentUris)
    {
        var excluded = agentUris.ToHashSet();
        var rest = Groups.Select(group => group.Where(x => !excluded.Contains(x)).ToArray())
            .Where(group => group.Length > 0).ToArray();

        return rest.Length == 0 ? null : new HandOver(OriginalNode, ActiveNode, rest);
    }

    // See AgentUriSet: value equality over the agents, so the dispatcher recognizes the same work
    public virtual bool Equals(HandOver? other)
        => other is not null && OriginalNode == other.OriginalNode && ActiveNode == other.ActiveNode
                             && AgentUriSet.AreEquivalent(AgentUris, other.AgentUris);

    public override int GetHashCode() => HashCode.Combine(OriginalNode, ActiveNode, AgentUriSet.HashOf(AgentUris));
}

/// <summary>
///     GH-6925. Sent by the leader to a node that is leaving. See <see cref="HandOver" />.
/// </summary>
internal record HandOverAgents(NodeDestination Destination, Uri[][] Groups) : IDeferredAgentWork, ISerializable
{
    public async Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        if (runtime is not WolverineRuntime { NodeController: { } controller })
        {
            return AgentCommands.Empty;
        }

        return [new AgentsStarted(await controller.HandOverAsync(Destination, Groups, cancellationToken))];
    }

    public virtual bool Equals(HandOverAgents? other)
        => other is not null && Destination == other.Destination &&
           AgentUriSet.AreEquivalent(Groups.SelectMany(x => x).ToArray(), other.Groups.SelectMany(x => x).ToArray());

    public override int GetHashCode()
        => HashCode.Combine(Destination, AgentUriSet.HashOf(Groups.SelectMany(x => x).ToArray()));

    // One line for the destination, then one per agent, with an empty line between groups. See AgentUriList: a newline
    // can't occur in a Uri
    public byte[] Write()
    {
        var text = new StringBuilder();
        text.Append(Destination.NodeId).Append(' ').Append(Destination.ControlUri).Append('\n');
        text.Append(Groups.Select(group => group.Select(x => x.ToString()).Join("\n")).Join("\n\n"));
        return Encoding.UTF8.GetBytes(text.ToString());
    }

    public static object Read(byte[] bytes)
    {
        var text = Encoding.UTF8.GetString(bytes);
        var endOfHeader = text.IndexOf('\n');
        var header = text[..endOfHeader].Split(' ', 2);

        var groups = text[(endOfHeader + 1)..]
            .Split("\n\n", StringSplitOptions.RemoveEmptyEntries)
            .Select(group => group.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(x => new Uri(x)).ToArray())
            .ToArray();

        return new HandOverAgents(new NodeDestination(Guid.Parse(header[0]), new Uri(header[1])), groups);
    }
}

/// <summary>
///     GH-6925. Sent by a node that is leaving the cluster to the leader, or to the node that should become it, so the
///     hand-over starts now instead of on the next health check. An older node logs it as an unknown message and
///     evaluates on its own schedule.
/// </summary>
internal record NodeIsLeaving : IAgentCommand, ISerializable
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        (runtime as WolverineRuntime)?.RequestHealthCheck();
        return Task.FromResult(AgentCommands.Empty);
    }

    public byte[] Write() => [];

    public static object Read(byte[] bytes) => new NodeIsLeaving();
}
