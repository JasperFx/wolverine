using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Agents;
using Xunit;

namespace Wolverine.ComplianceTests;

public abstract class NodePersistenceCompliance : IAsyncLifetime
{
    private IMessageStore _database = null!;

    public async ValueTask InitializeAsync()
    {
        _database = await buildCleanMessageStore();
    }

    protected abstract Task<IMessageStore> buildCleanMessageStore();

    public async ValueTask DisposeAsync()
    {
        await _database.DisposeAsync();
    }

    [Fact]
    public async Task returns_no_nodes_on_blank_slate()
    {
        var nodes = await _database.Nodes.LoadAllNodesAsync(CancellationToken.None);
        nodes.ShouldBeEmpty();
    }

    [Fact]
    public async Task persist_single_node()
    {
        var id = Guid.NewGuid();
        var node = new WolverineNode
        {
            NodeId = id,
            ControlUri = new Uri($"dbcontrol://{id}"),
            Description = Environment.MachineName,
            Version = new Version(1,2,3,0)
        };

        node.Capabilities.Add(new Uri("red://"));
        node.Capabilities.Add(new Uri("blue://"));
        node.Capabilities.Add(new Uri("green://"));

        var assignedId = await _database.Nodes.PersistAsync(node, CancellationToken.None);

        var nodes = await _database.Nodes.LoadAllNodesAsync(CancellationToken.None);
        var persisted = nodes.Single();
        persisted.NodeId.ShouldBe(id);
        persisted.AssignedNodeNumber.ShouldBe(assignedId);
        persisted.ControlUri.ShouldBe(node.ControlUri);
        persisted.Description.ShouldBe(node.Description);
        persisted.Version.ShouldBe(new Version(1,2,3,0));

        persisted.Capabilities.ShouldHaveTheSameElementsAs(node.Capabilities.ToArray());
    }

    [Fact]
    public async Task delete_a_single_node()
    {
        var id = Guid.NewGuid();
        var node = new WolverineNode
        {
            NodeId = id,
            ControlUri = new Uri($"dbcontrol://{id}"),
            Description = Environment.MachineName,

        };

        node.Capabilities.Add(new Uri("red://"));
        node.Capabilities.Add(new Uri("blue://"));
        node.Capabilities.Add(new Uri("green://"));


        var assignedNodeNumber = await _database.Nodes.PersistAsync(node, CancellationToken.None);

        // Adding capabilities to prove that the cascade works
        var agent1 = new Uri("red://leader");
        var agent2 = new Uri("red://five");
        var agent3 = new Uri("blue://leader");

        await _database.Nodes.AssignAgentsAsync(id, new[] { agent1, agent2, agent3 }, CancellationToken.None);

        await _database.Nodes.DeleteAsync(id, assignedNodeNumber);

        var nodes = await _database.Nodes.LoadAllNodesAsync(CancellationToken.None);
        nodes.ShouldBeEmpty();
    }

    [Fact]
    public async Task write_assignments()
    {
        var id = Guid.NewGuid();
        var node = new WolverineNode
        {
            NodeId = id,
            ControlUri = new Uri($"dbcontrol://{id}"),
            Description = Environment.MachineName,

        };

        node.Capabilities.Add(new Uri("red://"));
        node.Capabilities.Add(new Uri("blue://"));
        node.Capabilities.Add(new Uri("green://"));

        var assignedId = await _database.Nodes.PersistAsync(node, CancellationToken.None);

        var agent1 = new Uri("red://leader");
        var agent2 = new Uri("red://five");
        var agent3 = new Uri("blue://leader");

        await _database.Nodes.AssignAgentsAsync(id, new[] { agent1, agent2, agent3 }, CancellationToken.None);

        var nodes = await _database.Nodes.LoadAllNodesAsync(CancellationToken.None);
        var persisted = nodes.Single();
        persisted.ActiveAgents.OrderBy(x => x.ToString()).ShouldBe([agent3, agent2, agent1]);
    }

    [Fact]
    public async Task persist_a_node_and_write_assignments_at_full_agent_uri_length()
    {
        // GH-4280. write_assignments above uses "red://leader" -- twelve characters -- for a value that is
        // the PRIMARY KEY of wolverine_node_assignments, and Environment.MachineName for a node uri column
        // that really holds a "wolverinedb://sqlserver/host/schema/database". Neither ever came close to a
        // column width, so a provider that declared either one narrow stayed green across every store.
        var id = Guid.NewGuid();
        var node = new WolverineNode
        {
            NodeId = id,
            // wolverine_nodes.uri is the node's control uri, and on a database control queue that is a
            // "wolverinedb://sqlserver/host/schema/database" -- not the twelve characters this suite used.
            ControlUri = LongAgentUri.ForNode(),
            Description = Environment.MachineName
        };

        await _database.Nodes.PersistAsync(node, CancellationToken.None);

        var agent1 = LongAgentUri.ForAgent(1);
        var agent2 = LongAgentUri.ForAgent(2);
        var agent3 = LongAgentUri.ForAgent(3);

        await _database.Nodes.AssignAgentsAsync(id, [agent1, agent2, agent3], CancellationToken.None);

        var persisted = (await _database.Nodes.LoadAllNodesAsync(CancellationToken.None)).Single();

        persisted.ControlUri.ShouldBe(node.ControlUri);

        // Byte-identical on the way back out. A truncated assignment id is worse than a failed insert: the
        // agent looks assigned and never matches the agent it was supposed to name.
        persisted.ActiveAgents.OrderBy(x => x.ToString())
            .ShouldBe(new[] { agent1, agent2, agent3 }.OrderBy(x => x.ToString()));
    }

    [Fact]
    public async Task add_assignments_one_at_a_time()
    {
        var id = Guid.NewGuid();
        var node = new WolverineNode
        {
            NodeId = id,
            ControlUri = new Uri($"dbcontrol://{id}"),
            Description = Environment.MachineName,

        };

        node.Capabilities.Add(new Uri("red://"));
        node.Capabilities.Add(new Uri("blue://"));
        node.Capabilities.Add(new Uri("green://"));

        var assignedId = await _database.Nodes.PersistAsync(node, CancellationToken.None);

        var agent1 = new Uri("red://leader");
        var agent2 = new Uri("red://five");
        var agent3 = new Uri("blue://leader");

        await _database.Nodes.AddAssignmentAsync(id, agent1, CancellationToken.None);
        await _database.Nodes.AddAssignmentAsync(id, agent2, CancellationToken.None);
        await _database.Nodes.AddAssignmentAsync(id, agent3, CancellationToken.None);

        var persisted = await _database.Nodes.LoadNodeAsync(node.NodeId, CancellationToken.None);

        persisted!.ActiveAgents.OrderBy(x => x.ToString()).ShouldBe([agent3, agent2, agent1]);
    }

    [Fact]
    public async Task remove_an_assignment()
    {
        var id = Guid.NewGuid();
        var node = new WolverineNode
        {
            NodeId = id,
            ControlUri = new Uri($"dbcontrol://{id}"),
            Description = Environment.MachineName,

        };

        node.Capabilities.Add(new Uri("red://"));
        node.Capabilities.Add(new Uri("blue://"));
        node.Capabilities.Add(new Uri("green://"));

        var assignedId = await _database.Nodes.PersistAsync(node, CancellationToken.None);

        var agent1 = new Uri("red://leader");
        var agent2 = new Uri("red://five");
        var agent3 = new Uri("blue://leader");

        await _database.Nodes.AddAssignmentAsync(id, agent1, CancellationToken.None);
        await _database.Nodes.AddAssignmentAsync(id, agent2, CancellationToken.None);
        await _database.Nodes.AddAssignmentAsync(id, agent3, CancellationToken.None);

        // Now remove 1
        await _database.Nodes.RemoveAssignmentAsync(id, agent1, CancellationToken.None);

        var nodes = await _database.Nodes.LoadAllNodesAsync(CancellationToken.None);
        var persisted = nodes.Single();
        persisted.ActiveAgents.OrderBy(x => x.ToString()).ShouldBe([agent3, agent2]);
    }

    // GH-4407: assignment ownership. The table holds one row per agent, so these pin down who may change
    // whose row. A delete that was not owner-scoped let a node stopping a copy it did not own take the
    // owner's claim with it -- and nothing here used to say that was wrong.

    private async Task<Guid> persistNodeAsync()
    {
        var node = createNode();
        await _database.Nodes.PersistAsync(node, CancellationToken.None);
        return node.NodeId;
    }

    private async Task<Guid?> ownerOfAsync(Uri agentUri)
    {
        var nodes = await _database.Nodes.LoadAllNodesAsync(CancellationToken.None);
        return nodes.FirstOrDefault(x => x.ActiveAgents.Contains(agentUri))?.NodeId;
    }

    [Fact]
    public async Task removing_an_assignment_owned_by_another_node_is_a_no_op()
    {
        var owner = await persistNodeAsync();
        var other = await persistNodeAsync();
        var agent = new Uri("red://one");

        await _database.Nodes.AddAssignmentAsync(owner, agent, CancellationToken.None);

        await _database.Nodes.RemoveAssignmentAsync(other, agent, CancellationToken.None);

        (await ownerOfAsync(agent)).ShouldBe(owner);
    }

    [Fact]
    public async Task add_assignment_moves_the_row_to_the_new_node()
    {
        var first = await persistNodeAsync();
        var second = await persistNodeAsync();
        var agent = new Uri("red://one");

        await _database.Nodes.AddAssignmentAsync(first, agent, CancellationToken.None);
        await _database.Nodes.AddAssignmentAsync(second, agent, CancellationToken.None);

        (await ownerOfAsync(agent)).ShouldBe(second);
    }

    [Fact]
    public async Task claiming_an_unowned_assignment_takes_it()
    {
        var node = await persistNodeAsync();
        var agent = new Uri("red://one");

        (await _database.Nodes.TryClaimAssignmentAsync(node, agent, CancellationToken.None)).ShouldBeTrue();

        (await ownerOfAsync(agent)).ShouldBe(node);
    }

    [Fact]
    public async Task claiming_an_assignment_a_peer_owns_leaves_it_alone()
    {
        var owner = await persistNodeAsync();
        var claimant = await persistNodeAsync();
        var agent = new Uri("red://one");

        await _database.Nodes.AddAssignmentAsync(owner, agent, CancellationToken.None);

        (await _database.Nodes.TryClaimAssignmentAsync(claimant, agent, CancellationToken.None)).ShouldBeFalse();

        (await ownerOfAsync(agent)).ShouldBe(owner);
    }

    [Fact]
    public async Task claiming_an_assignment_this_node_already_owns_succeeds()
    {
        var node = await persistNodeAsync();
        var agent = new Uri("red://one");

        await _database.Nodes.AddAssignmentAsync(node, agent, CancellationToken.None);

        (await _database.Nodes.TryClaimAssignmentAsync(node, agent, CancellationToken.None)).ShouldBeTrue();

        (await ownerOfAsync(agent)).ShouldBe(node);
    }

    [Fact]
    public async Task persisting_nodes_assigns_each_its_own_number()
    {
        // GH-5430: a node arrives with WolverineNode's default number, and the store assigns the real one. SQLite
        // wrote the default back, so every node in a Balanced cluster was node 1 and owned every other node's rows.
        // The numbers only move forward: a node ejected as stale keeps its number when it re-registers
        WolverineNode fresh()
        {
            var id = Guid.NewGuid();
            return new WolverineNode
            {
                NodeId = id,
                ControlUri = $"dbcontrol://{id}".ToUri(),
                Version = new Version(2, 0, 1)
            };
        }

        var first = await _database.Nodes.PersistAsync(fresh(), CancellationToken.None);
        var second = await _database.Nodes.PersistAsync(fresh(), CancellationToken.None);
        var third = await _database.Nodes.PersistAsync(fresh(), CancellationToken.None);

        new[] { first, second, third }.Distinct().Count().ShouldBe(3);
        first.ShouldBeGreaterThan(0);
        second.ShouldBeGreaterThan(0);
        third.ShouldBeGreaterThan(0);

        var persisted = await _database.Nodes.LoadAllNodesAsync(CancellationToken.None);
        persisted.Select(x => x.AssignedNodeNumber).OrderBy(x => x)
            .ShouldBe(new[] { first, second, third }.OrderBy(x => x));
    }

    private int _count = 0;
    private WolverineNode createNode()
    {
        var id = Guid.NewGuid();
        return new WolverineNode
        {
            NodeId = id,
            ControlUri = $"dbcontrol://{id}".ToUri(),
            AssignedNodeNumber = ++_count,
            Version = new Version(2, 0, 1)
        };
    }

    [Fact]
    public async Task delete_old_node_records_does_not_throw_on_empty_table()
    {
        // Should not throw even with no records
        await _database.Nodes.DeleteOldNodeRecordsAsync(5);
    }

    [Fact]
    public async Task delete_old_node_records_with_zero_retain_does_not_throw()
    {
        // retainCount <= 0 should be a safe no-op
        await _database.Nodes.DeleteOldNodeRecordsAsync(0);
    }

    [Fact]
    public async Task mark_health_check_reports_whether_the_node_row_exists()
    {
        var node1 = createNode();
        var node2 = createNode();
        var missing = createNode();

        await _database.Nodes.PersistAsync(node1, CancellationToken.None);
        await _database.Nodes.PersistAsync(node2, CancellationToken.None);
        // 'missing' is deliberately NOT persisted.

        // GH-3604 / D2: MarkHealthCheckAsync returns true for a live row and must NOT blindly insert a
        // skeleton for a missing one -- it returns false so the controller can re-register with real identity.
        (await _database.Nodes.MarkHealthCheckAsync(node1, CancellationToken.None)).ShouldBeTrue();
        (await _database.Nodes.MarkHealthCheckAsync(node2, CancellationToken.None)).ShouldBeTrue();
        (await _database.Nodes.MarkHealthCheckAsync(missing, CancellationToken.None)).ShouldBeFalse();

        var nodes = await _database.Nodes.LoadAllNodesAsync(CancellationToken.None);
        nodes.Count.ShouldBe(2);
        nodes.Any(x => x.NodeId == missing.NodeId).ShouldBeFalse();
    }

    [Fact]
    public async Task reregister_after_ejection_preserves_identity_and_restores_assignments()
    {
        // Regression coverage for GH-3604 / D2. A peer deletes a still-live node's row (and, via the
        // assignment FK cascade, its assignment rows). The node's next heartbeat must be able to resurrect
        // itself with the SAME node number, the SAME capabilities, and its agent assignments restored --
        // instead of a fresh skeleton with a new number and no capabilities (which drops the node out of
        // capability-matched distribution). This exercises the persistence primitives the controller uses.
        var id = Guid.NewGuid();
        var node = new WolverineNode
        {
            NodeId = id,
            ControlUri = new Uri($"dbcontrol://{id}"),
            Description = Environment.MachineName,
            Version = new Version(4, 5, 6, 0)
        };
        node.Capabilities.Add(new Uri("red://"));
        node.Capabilities.Add(new Uri("blue://"));
        node.Capabilities.Add(new Uri("green://"));

        var assignedNumber = await _database.Nodes.PersistAsync(node, CancellationToken.None);
        node.AssignedNodeNumber = assignedNumber;

        var agent1 = new Uri("red://leader");
        var agent2 = new Uri("blue://five");
        await _database.Nodes.AssignAgentsAsync(id, new[] { agent1, agent2 }, CancellationToken.None);

        // A peer ejects the still-live node: delete the row + its assignments.
        await _database.Nodes.DeleteAsync(id, assignedNumber);
        (await _database.Nodes.LoadAllNodesAsync(CancellationToken.None)).ShouldBeEmpty();

        // The node's next heartbeat sees the row is gone (false) and re-registers with its real identity.
        (await _database.Nodes.MarkHealthCheckAsync(node, CancellationToken.None)).ShouldBeFalse();
        await _database.Nodes.ReregisterNodeAsync(node, CancellationToken.None);
        (await _database.Nodes.TryClaimAssignmentAsync(id, agent1, CancellationToken.None)).ShouldBeTrue();
        (await _database.Nodes.TryClaimAssignmentAsync(id, agent2, CancellationToken.None)).ShouldBeTrue();

        var nodes = await _database.Nodes.LoadAllNodesAsync(CancellationToken.None);
        var resurrected = nodes.Single();
        resurrected.NodeId.ShouldBe(id);
        resurrected.AssignedNodeNumber.ShouldBe(assignedNumber);
        resurrected.Capabilities.OrderBy(x => x.ToString())
            .ShouldBe([new Uri("blue://"), new Uri("green://"), new Uri("red://")]);
        resurrected.ActiveAgents.OrderBy(x => x.ToString()).ShouldBe([agent2, agent1]);
    }

    private static readonly Uri VersionTwoPause = new("event-subscriptions-version://marten/main/trips/all/v2");

    private static Uri tripsVersionTwoIn(string database, string? tenant = null)
        => new($"event-subscriptions://marten/main/localhost.{database}/trips/all/v2{(tenant == null ? "" : "/" + tenant)}");

    private async Task<WolverineNode> persistNodeAsync(bool understandsPatterns, params Uri[] agents)
    {
        var id = Guid.NewGuid();
        var node = new WolverineNode { NodeId = id, ControlUri = new Uri($"dbcontrol://{id}") };
        node.Capabilities.AddRange(agents);
        if (understandsPatterns) node.Capabilities.Add(NodeAgentController.PatternRestrictionsCapabilityUri);

        node.AssignedNodeNumber = await _database.Nodes.PersistAsync(node, CancellationToken.None);
        return node;
    }

    private Task<RestrictionWrite> writeAsync(Uri uri, AgentRestrictionType type)
    {
        var incoming = new AgentRestrictions([new AgentRestriction(Guid.NewGuid(), uri, type, 0)]);
        return AgentRestrictionPatternCompatibility.MergeAndPersistAsync(_database.Nodes, incoming, r => r, [], null,
            CancellationToken.None);
    }

    /// <summary>
    ///     A version-wide pause is one ordinary Paused row whose URI is a pattern. It reads back byte-identical, and the
    ///     loaded restrictions pause every agent of that version, in any database and for any tenant.
    /// </summary>
    [Fact]
    public async Task a_version_wide_pause_round_trips_as_one_row()
    {
        await persistNodeAsync(true, tripsVersionTwoIn("tenant_a"));

        await writeAsync(VersionTwoPause, AgentRestrictionType.Paused);

        var state = await _database.Nodes.LoadNodeAgentStateAsync(CancellationToken.None);
        var row = state.Restrictions.Current.ShouldHaveSingleItem();
        row.AgentUri.ToString().ShouldBe(VersionTwoPause.ToString());
        row.Type.ShouldBe(AgentRestrictionType.Paused);

        state.Restrictions.IsPaused(tripsVersionTwoIn("tenant_a")).ShouldBeTrue();
        state.Restrictions.IsPaused(tripsVersionTwoIn("tenant_b", "added_later")).ShouldBeTrue();
        state.Restrictions.IsPaused(new Uri("event-subscriptions://marten/main/localhost.tenant_a/trips/all"))
            .ShouldBeFalse();

        // The node's capability marker round-trips too: it is what tells the writer no exact rows are needed
        NodeAgentController.SupportsPatternRestrictions(state.Nodes.Single()).ShouldBeTrue();
    }

    /// <summary>
    ///     With a live node that predates patterns, the pause also stores an exact row per agent that exists, and
    ///     resuming deletes them along with the pattern row. No schema change: they are all ordinary rows.
    /// </summary>
    [Fact]
    public async Task a_version_wide_pause_stores_and_clears_exact_rows_for_an_older_node()
    {
        Uri[] agents = [tripsVersionTwoIn("tenant_a"), tripsVersionTwoIn("tenant_b")];
        await persistNodeAsync(true, agents);
        await persistNodeAsync(false, agents);

        await writeAsync(VersionTwoPause, AgentRestrictionType.Paused);

        var paused = await _database.Nodes.LoadNodeAgentStateAsync(CancellationToken.None);
        paused.Restrictions.Current.Count.ShouldBe(3);
        foreach (var agent in agents)
        {
            var exact = paused.Restrictions.Current.Single(x => x.AgentUri == agent);
            exact.Type.ShouldBe(AgentRestrictionType.Paused);
            exact.Id.ShouldBe(AgentRestrictions.CompatibilityIdFor(VersionTwoPause, agent));

            // What an older leader reads: exact rows only
            paused.Restrictions.AsReadByOlderNodes().IsPaused(agent).ShouldBeTrue();
        }

        await writeAsync(VersionTwoPause, AgentRestrictionType.None);

        var resumed = await _database.Nodes.LoadNodeAgentStateAsync(CancellationToken.None);
        resumed.Restrictions.Current.ShouldBeEmpty();
    }

    [Fact]
    public async Task clear_all_wipes_node_records_and_their_assignments()
    {
        // GH-3986. ClearAllAsync() is what a Solo-mode start calls to sweep the node records a previous
        // Balanced-mode run left behind, so it has to work when the rows it deletes were written by an
        // earlier *process*, not by this one. RavenDB's implementation deleted by tracked entity, which
        // only works if the same session loaded it, and threw InvalidOperationException on every stale
        // node. Two nodes, so a provider that only clears the first one is caught as well.
        var first = createNode();
        var second = createNode();

        first.AssignedNodeNumber = await _database.Nodes.PersistAsync(first, CancellationToken.None);
        second.AssignedNodeNumber = await _database.Nodes.PersistAsync(second, CancellationToken.None);

        var agent1 = new Uri("red://leader");
        var agent2 = new Uri("red://five");
        var agent3 = new Uri("blue://leader");

        await _database.Nodes.AssignAgentsAsync(first.NodeId, new[] { agent1, agent2 }, CancellationToken.None);
        await _database.Nodes.AssignAgentsAsync(second.NodeId, new[] { agent3 }, CancellationToken.None);

        await _database.Nodes.ClearAllAsync(CancellationToken.None);

        (await _database.Nodes.LoadAllNodesAsync(CancellationToken.None)).ShouldBeEmpty();

        // The assignments have to go too, not just the node rows. Re-registering the same node id is the
        // provider-agnostic way to see them: if the assignment records survived, they reattach here.
        await _database.Nodes.ReregisterNodeAsync(first, CancellationToken.None);

        var reregistered = (await _database.Nodes.LoadAllNodesAsync(CancellationToken.None)).Single();
        reregistered.NodeId.ShouldBe(first.NodeId);
        reregistered.ActiveAgents.ShouldBeEmpty();
    }
}
