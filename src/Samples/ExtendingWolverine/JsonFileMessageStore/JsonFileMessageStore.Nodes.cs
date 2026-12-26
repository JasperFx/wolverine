using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;

namespace JsonFileMessageStore;

#region sample_json_file_nodes

public partial class JsonFileMessageStore : INodeAgentPersistence, IListenerStore
{
    private static readonly TimeSpan LeadershipLease = TimeSpan.FromMinutes(5);

    private Guid thisNode => _options.UniqueNodeId;

    // ---- Leader election ----

    // A lease and not a lock: a leader that crashed cannot release anything. The leader renews it by calling this again
    public Task<bool> TryAttainLeadershipLockAsync(CancellationToken token)
    {
        return _database.TransactAsync(data =>
        {
            var now = _clock.GetUtcNow();
            if (data.Leader != null && data.Leader.NodeId != thisNode && data.Leader.Expires > now) return false;

            data.Leader = new LeaderLease(thisNode, now.Add(LeadershipLease));
            return true;
        }, token);
    }

    public Task<bool> HasLeadershipLockAsync(CancellationToken token)
    {
        return _database.ReadAsync(
            data => data.Leader?.NodeId == thisNode && data.Leader.Expires > _clock.GetUtcNow(), token);
    }

    public Task ReleaseLeadershipLockAsync()
    {
        return _database.TransactAsync(data =>
        {
            if (data.Leader?.NodeId == thisNode) data.Leader = null;
        });
    }

    // ---- The nodes ----

    // The number is what goes into OwnerId. Never 0, and never one that was used before
    public Task<int> PersistAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            node.AssignedNodeNumber = ++data.LastNodeNumber;
            node.LastHealthCheck = _clock.GetUtcNow();

            save(data, node);
            return node.AssignedNodeNumber;
        }, cancellationToken);
    }

    // A node that was taken for dead, but was only slow, comes back with the number it had
    public Task ReregisterNodeAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        node.LastHealthCheck = _clock.GetUtcNow();
        return _database.TransactAsync(data => save(data, node), cancellationToken);
    }

    private static void save(StoredData data, WolverineNode node)
    {
        data.Nodes.RemoveAll(x => x.NodeId == node.NodeId);
        data.Nodes.Add(node);
    }

    // The heart beat. False tells the node that the others have given up on it. Never insert it here
    public Task<bool> MarkHealthCheckAsync(WolverineNode node, CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            var existing = data.Nodes.FirstOrDefault(x => x.NodeId == node.NodeId);
            if (existing == null) return false;

            existing.LastHealthCheck = _clock.GetUtcNow();
            return true;
        }, cancellationToken);
    }

    // On shut down, or when the leader finds a node dead. Its agents and its messages become available to the others
    public Task DeleteAsync(Guid nodeId, int assignedNodeNumber)
    {
        return _database.TransactAsync(data =>
        {
            data.Nodes.RemoveAll(x => x.NodeId == nodeId);
            foreach (var uri in assignedTo(data, nodeId)) data.Assignments.Remove(uri.ToString());

            releaseOwnership(data, assignedNodeNumber);
        });
    }

    public Task<IReadOnlyList<WolverineNode>> LoadAllNodesAsync(CancellationToken cancellationToken)
    {
        return _database.ReadAsync(loadNodes, cancellationToken);
    }

    public Task<WolverineNode?> LoadNodeAsync(Guid nodeId, CancellationToken cancellationToken)
    {
        return _database.ReadAsync(data => loadNodes(data).FirstOrDefault(x => x.NodeId == nodeId), cancellationToken);
    }

    private static IReadOnlyList<WolverineNode> loadNodes(StoredData data)
    {
        foreach (var node in data.Nodes)
        {
            node.ActiveAgents.Clear();
            node.ActiveAgents.AddRange(assignedTo(data, node.NodeId));
        }

        return data.Nodes;
    }

    private static Uri[] assignedTo(StoredData data, Guid nodeId)
    {
        return data.Assignments.Where(x => x.Value == nodeId).Select(x => new Uri(x.Key)).ToArray();
    }

    public Task ClearAllAsync(CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            data.Nodes.Clear();
            data.Assignments.Clear();
        }, cancellationToken);
    }

    public Task OverwriteHealthCheckTimeAsync(Guid nodeId, DateTimeOffset lastHeartbeatTime)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var node in data.Nodes.Where(x => x.NodeId == nodeId)) node.LastHealthCheck = lastHeartbeatTime;
        });
    }

    // ---- Which agent runs on which node ----

    public Task AssignAgentsAsync(Guid nodeId, IReadOnlyList<Uri> agents, CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var agent in agents) data.Assignments[agent.ToString()] = nodeId;
        }, cancellationToken);
    }

    public Task AddAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        return AssignAgentsAsync(nodeId, [agentUri], cancellationToken);
    }

    // Unlike the two above, this one never takes an agent away from another node
    public Task<bool> TryClaimAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            data.Assignments.TryAdd(agentUri.ToString(), nodeId);
            return data.Assignments[agentUri.ToString()] == nodeId;
        }, cancellationToken);
    }

    public Task RemoveAssignmentAsync(Guid nodeId, Uri agentUri, CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            // It may be running somewhere else by now
            if (data.Assignments.TryGetValue(agentUri.ToString(), out var owner) && owner == nodeId)
            {
                data.Assignments.Remove(agentUri.ToString());
            }
        }, cancellationToken);
    }

    public Task PersistAgentRestrictionsAsync(IReadOnlyList<AgentRestriction> restrictions,
        CancellationToken cancellationToken)
    {
        return _database.TransactAsync(data =>
        {
            foreach (var restriction in restrictions)
            {
                data.Restrictions.RemoveAll(x => x.Id == restriction.Id);
                if (restriction.Type != AgentRestrictionType.None) data.Restrictions.Add(restriction);
            }
        }, cancellationToken);
    }

    // All the leader needs to know to hand out the work
    public Task<NodeAgentState> LoadNodeAgentStateAsync(CancellationToken cancellationToken)
    {
        return _database.ReadAsync(
            data => new NodeAgentState(loadNodes(data), new AgentRestrictions([.. data.Restrictions])),
            cancellationToken);
    }

    // ---- A log of what happened in the cluster ----

    public Task LogRecordsAsync(params NodeRecord[] records)
    {
        return _database.TransactAsync(data => data.Records.AddRange(records));
    }

    public Task<IReadOnlyList<NodeRecord>> FetchRecentRecordsAsync(int count)
    {
        return _database.ReadAsync<IReadOnlyList<NodeRecord>>(data => data.Records.TakeLast(count).ToArray());
    }

    public Task DeleteOldNodeRecordsAsync(int retainCount)
    {
        return _database.TransactAsync(data => { data.Records = data.Records.TakeLast(retainCount).ToList(); });
    }

    // ---- IListenerStore: listeners that were added while the application was running ----

    public Task RegisterListenerAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        return _database.TransactAsync(data =>
        {
            if (!data.Listeners.Contains(uri)) data.Listeners.Add(uri);
        }, cancellationToken);
    }

    public Task RemoveListenerAsync(Uri uri, CancellationToken cancellationToken = default)
    {
        return _database.TransactAsync(data => { data.Listeners.Remove(uri); }, cancellationToken);
    }

    public Task<IReadOnlyList<Uri>> AllListenersAsync(CancellationToken cancellationToken = default)
    {
        return _database.ReadAsync<IReadOnlyList<Uri>>(data => data.Listeners, cancellationToken);
    }
}

#endregion
