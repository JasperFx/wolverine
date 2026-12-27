using CoreTests.Runtime.Agents.Workloads;
using CoreTests.Transports;
using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents.VersionPause;

/// <summary>
///     The version pattern's grammar, <see cref="AgentRestrictions.IsPaused" />, the leader's grid, and the exact rows a
///     pattern pause writes for nodes that predate it.
/// </summary>
public class version_wide_pause_matching
{
    private static readonly EventStoreIdentity Main = new("main", "marten");

    // Built with the real composition, so the tests follow JasperFx's shard grammar rather than a copy of it
    private static Uri agent(string database, string projection = "Trips", uint version = 1, string? tenant = null,
        EventStoreIdentity? store = null, string shardKey = "All")
        => EventSubscriptionAgentFamily.UriFor(store ?? Main, DatabaseId.Parse($"localhost.{database}"),
            ShardName.Compose(projection, shardKey, tenant!, version));

    private static Uri pattern(uint version, string projection = "Trips", string shardKey = "All")
        => EventSubscriptionAgentFamily.VersionPatternUriFor(Main, projection, shardKey, version);

    // ---------------------------------------------------------------------------------------------------------------
    // The grammar

    [Fact]
    public void the_pattern_uri_names_the_store_projection_shard_and_version()
    {
        pattern(2).ShouldBe(new Uri("event-subscriptions-version://marten/main/trips/all/v2"));
        EventSubscriptionAgentFamily.IsVersionPattern(pattern(2)).ShouldBeTrue();
        EventSubscriptionAgentFamily.IsVersionPattern(agent("one", version: 2)).ShouldBeFalse();
    }

    [Fact]
    public void the_pattern_from_a_shard_name_ignores_its_tenant()
    {
        var shard = ShardName.Compose("Trips", "All", "tenant_a", 2);
        EventSubscriptionAgentFamily.VersionPatternUriFor(Main, shard).ShouldBe(pattern(2));
    }

    [Theory]
    [InlineData("one", null)]
    [InlineData("two", null)]
    [InlineData("one", "tenant_a")]
    [InlineData("three", "tenant_b")]
    public void a_pattern_covers_its_version_in_every_database_and_for_every_tenant(string database, string? tenant)
    {
        EventSubscriptionAgentFamily.CoversVersion(pattern(2), agent(database, version: 2, tenant: tenant))
            .ShouldBeTrue();
    }

    [Fact]
    public void version_one_covers_the_unversioned_agent_uri()
    {
        agent("one").ToString().ShouldNotContain("/v1");
        EventSubscriptionAgentFamily.CoversVersion(pattern(1), agent("one")).ShouldBeTrue();
        EventSubscriptionAgentFamily.CoversVersion(pattern(1), agent("one", tenant: "tenant_a")).ShouldBeTrue();
    }

    [Fact]
    public void a_pattern_covers_nothing_else()
    {
        var p = pattern(2);
        EventSubscriptionAgentFamily.CoversVersion(p, agent("one", version: 1)).ShouldBeFalse();
        EventSubscriptionAgentFamily.CoversVersion(p, agent("one", version: 3)).ShouldBeFalse();
        EventSubscriptionAgentFamily.CoversVersion(p, agent("one", projection: "Invoices", version: 2)).ShouldBeFalse();
        EventSubscriptionAgentFamily.CoversVersion(p, agent("one", version: 2, shardKey: "Other")).ShouldBeFalse();
        EventSubscriptionAgentFamily.CoversVersion(p, agent("one", version: 2, store: new EventStoreIdentity("other", "marten")))
            .ShouldBeFalse();
        EventSubscriptionAgentFamily.CoversVersion(p, agent("one", version: 2, store: new EventStoreIdentity("main", "polecat")))
            .ShouldBeFalse();
        EventSubscriptionAgentFamily.CoversVersion(p, new Uri("fake://trips")).ShouldBeFalse();

        // An agent URI is no pattern
        EventSubscriptionAgentFamily.CoversVersion(agent("one", version: 2), agent("one", version: 2)).ShouldBeFalse();
    }

    [Fact]
    public void a_hand_written_pattern_is_matched_case_insensitively_and_with_a_bare_version()
    {
        var handWritten = new Uri("event-subscriptions-version://Marten/Main/TRIPS/All/2");
        EventSubscriptionAgentFamily.CoversVersion(handWritten, agent("one", version: 2, tenant: "t")).ShouldBeTrue();
    }

    [Fact]
    public void a_malformed_pattern_covers_nothing()
    {
        EventSubscriptionAgentFamily.CoversVersion(new Uri("event-subscriptions-version://marten/main/trips/all"),
            agent("one")).ShouldBeFalse();
        EventSubscriptionAgentFamily.CoversVersion(new Uri("event-subscriptions-version://marten/main/trips/all/vx"),
            agent("one")).ShouldBeFalse();
    }

    [Fact]
    public void the_version_key_drops_the_database_and_the_tenant()
    {
        EventSubscriptionAgentFamily.VersionKeyOf(agent("one", version: 2, tenant: "a"))
            .ShouldBe(EventSubscriptionAgentFamily.VersionKeyOf(agent("two", version: 2)));
        EventSubscriptionAgentFamily.VersionKeyOf(new Uri("fake://one")).ShouldBeNull();
    }

    [Fact]
    public void the_family_offers_its_pattern_grammar()
    {
        var store = Substitute.For<IEventStore>();
        store.Identity.Returns(Main);
        IAgentFamilyPatterns family = new EventSubscriptionAgentFamily([store], []);

        family.PatternScheme.ShouldBe(EventSubscriptionAgentFamily.VersionPatternSchemeName);
        family.Covers(pattern(2), agent("one", version: 2)).ShouldBeTrue();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // AgentRestrictions

    [Fact]
    public void is_paused_applies_exact_and_pattern_restrictions()
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PauseAgent(pattern(2));
        restrictions.PauseAgent(new Uri("fake://one"));

        restrictions.IsPaused(agent("one", version: 2)).ShouldBeTrue();
        restrictions.IsPaused(agent("two", version: 2, tenant: "a")).ShouldBeTrue();
        restrictions.IsPaused(new Uri("fake://one")).ShouldBeTrue();

        restrictions.IsPaused(agent("one", version: 1)).ShouldBeFalse();
        restrictions.IsPaused(new Uri("fake://two")).ShouldBeFalse();
    }

    [Fact]
    public void find_paused_agent_uris_still_returns_every_paused_row()
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PauseAgent(pattern(2));
        restrictions.PauseAgent(new Uri("fake://one"));

        restrictions.FindPausedAgentUris().ShouldBe([pattern(2), new Uri("fake://one")], ignoreOrder: true);
        restrictions.FindPausedPatterns().ShouldBe([pattern(2)]);
        restrictions.HasPausedPatterns.ShouldBeTrue();
        restrictions.IsPattern(pattern(2)).ShouldBeTrue();
        restrictions.IsPattern(new Uri("fake://one")).ShouldBeFalse();
    }

    [Fact]
    public void is_paused_follows_every_change()
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.IsPaused(agent("one", version: 2)).ShouldBeFalse();

        restrictions.PauseAgent(pattern(2));
        restrictions.IsPaused(agent("one", version: 2)).ShouldBeTrue();

        restrictions.RestartAgent(pattern(2));
        restrictions.IsPaused(agent("one", version: 2)).ShouldBeFalse();
        restrictions.HasPausedPatterns.ShouldBeFalse();

        restrictions.Current = [new AgentRestriction(Guid.NewGuid(), pattern(2), AgentRestrictionType.Paused, 0)];
        restrictions.IsPaused(agent("one", version: 2)).ShouldBeTrue();
    }

    [Fact]
    public void merging_a_resume_of_the_pattern_clears_it()
    {
        var stored = new AgentRestrictions([new AgentRestriction(Guid.NewGuid(), pattern(2), AgentRestrictionType.Paused, 0)]);
        stored.MergeChanges(new AgentRestrictions([new AgentRestriction(Guid.NewGuid(), pattern(2), AgentRestrictionType.None, 0)]));

        stored.IsPaused(agent("one", version: 2)).ShouldBeFalse();
        stored.FindChanges().Single().Type.ShouldBe(AgentRestrictionType.None);
    }

    [Fact]
    public void a_custom_family_can_register_its_own_pattern_grammar()
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PauseAgent(new Uri("reports-all://"));

        restrictions.IsPaused(new Uri("reports://daily")).ShouldBeFalse();

        restrictions.UsePatterns(new ReportsPatterns());
        restrictions.IsPaused(new Uri("reports://daily")).ShouldBeTrue();
        restrictions.IsPaused(new Uri("fake://daily")).ShouldBeFalse();
    }

    [Fact]
    public void an_older_node_reads_a_pattern_row_as_an_exact_restriction_that_matches_no_agent()
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PauseAgent(pattern(2));

        var older = restrictions.AsReadByOlderNodes();
        older.IsPaused(agent("one", version: 2)).ShouldBeFalse();
        older.HasPausedPatterns.ShouldBeFalse();

        // And the older grid has no agent of that URI, so applying it does nothing
        var grid = new AssignmentGrid();
        grid.WithAgents(agent("one", version: 2));
        grid.WithNode(1, Guid.NewGuid()).HasCapabilities([agent("one", version: 2)]);
        grid.ApplyRestrictions(older);
        grid.AgentFor(agent("one", version: 2)).IsPaused.ShouldBeFalse();
    }

    // ---------------------------------------------------------------------------------------------------------------
    // The leader's grid

    [Fact]
    public void the_grid_pauses_every_covered_agent_and_stops_the_running_ones()
    {
        Uri[] v2 = [agent("one", version: 2), agent("two", version: 2, tenant: "a"), agent("two", version: 2, tenant: "b")];
        Uri[] v1 = [agent("one"), agent("two")];

        var grid = new AssignmentGrid();
        grid.WithAgents([..v2, ..v1]);
        var node = grid.WithNode(1, Guid.NewGuid()).HasCapabilities([..v2, ..v1]).Running([..v2, ..v1]);

        var restrictions = new AgentRestrictions([]);
        restrictions.PauseAgent(pattern(2));
        grid.ApplyRestrictions(restrictions);

        foreach (var uri in v2)
        {
            var paused = grid.AgentFor(uri);
            paused.IsPaused.ShouldBeTrue();
            paused.UnplacedReason.ShouldBe(UnplacedReason.Paused);
            paused.TryBuildAssignmentCommand(out var command).ShouldBeTrue();
            command.ShouldBeOfType<StopRemoteAgent>();
        }

        foreach (var uri in v1)
        {
            grid.AgentFor(uri).IsPaused.ShouldBeFalse();
            grid.AgentFor(uri).AssignedNode.ShouldBe(node);
        }
    }

    [Fact]
    public void an_agent_the_grid_learns_about_later_is_paused_by_the_next_evaluation()
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PauseAgent(pattern(2));

        // The tenant database three did not exist when the pause was written
        var grid = new AssignmentGrid();
        grid.WithAgents(agent("one", version: 2), agent("three", version: 2, tenant: "new"));
        grid.WithNode(1, Guid.NewGuid());
        grid.ApplyRestrictions(restrictions);

        grid.AgentFor(agent("three", version: 2, tenant: "new")).IsPaused.ShouldBeTrue();
        grid.AgentFor(agent("three", version: 2, tenant: "new")).UnplacedReason.ShouldBe(UnplacedReason.Paused);
    }

    // ---------------------------------------------------------------------------------------------------------------
    // Nodes that predate patterns

    [Fact]
    public void every_node_advertises_that_it_understands_patterns()
    {
        var capabilities = NodeAgentController.BuildCapabilities(new DurabilitySettings(), []);
        capabilities.ShouldContain(NodeAgentController.PatternRestrictionsCapabilityUri);
        NodeAgentController.IsNodeMarker(NodeAgentController.PatternRestrictionsCapabilityUri).ShouldBeTrue();

        var node = new WolverineNode();
        node.Capabilities.AddRange(capabilities);
        NodeAgentController.SupportsPatternRestrictions(node).ShouldBeTrue();
        NodeAgentController.SupportsPatternRestrictions(new WolverineNode()).ShouldBeFalse();
    }

    [Fact]
    public void the_compatibility_id_is_stable_and_distinct()
    {
        var id = AgentRestrictions.CompatibilityIdFor(pattern(2), agent("one", version: 2));
        id.ShouldBe(AgentRestrictions.CompatibilityIdFor(pattern(2), agent("one", version: 2)));
        id.ShouldNotBe(AgentRestrictions.CompatibilityIdFor(pattern(2), agent("two", version: 2)));
        id.ShouldNotBe(AgentRestrictions.CompatibilityIdFor(pattern(3), agent("one", version: 2)));
    }

    private static WolverineNode nodeWith(int number, bool understandsPatterns, params Uri[] capabilities)
    {
        var node = new WolverineNode { NodeId = Guid.NewGuid(), AssignedNodeNumber = number };
        node.Capabilities.AddRange(capabilities);
        if (understandsPatterns) node.Capabilities.Add(NodeAgentController.PatternRestrictionsCapabilityUri);
        return node;
    }

    private static AgentRestrictions pause(Uri uri)
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PauseAgent(uri);
        return restrictions;
    }

    private static AgentRestrictions resume(Uri uri)
        => new([new AgentRestriction(Guid.NewGuid(), uri, AgentRestrictionType.None, 0)]);

    [Fact]
    public void no_exact_rows_when_every_live_node_understands_patterns()
    {
        Uri[] agents = [agent("one", version: 2), agent("two", version: 2)];
        var nodes = new[] { nodeWith(1, true, agents), nodeWith(2, true, agents) };

        var merged = new AgentRestrictions([]);
        var incoming = pause(pattern(2));
        merged.MergeChanges(incoming);

        var result = AgentRestrictionPatternCompatibility.Apply(incoming, merged, nodes, []);

        result.CompatibilityRowsAdded.ShouldBe(0);
        merged.FindChanges().Select(x => x.AgentUri).ShouldBe([pattern(2)]);
    }

    [Fact]
    public void exact_rows_for_the_agents_that_exist_now_when_a_live_node_predates_patterns()
    {
        Uri[] v2 = [agent("one", version: 2), agent("two", version: 2, tenant: "a")];
        var nodes = new[]
        {
            nodeWith(1, true, [..v2, agent("one")]),
            nodeWith(2, false, [..v2, agent("one")])
        };
        nodes[1].ActiveAgents.Add(agent("three", version: 2));

        var merged = new AgentRestrictions([]);
        var incoming = pause(pattern(2));
        merged.MergeChanges(incoming);

        // Agents the writing node enumerates beyond the node table count too
        var result = AgentRestrictionPatternCompatibility.Apply(incoming, merged, nodes, [agent("four", version: 2)]);

        result.NodesWithoutPatternSupport.ShouldBe([2]);
        result.CompatibilityRowsAdded.ShouldBe(4);

        var exact = merged.FindChanges().Where(x => !merged.IsPattern(x.AgentUri)).ToArray();
        exact.Select(x => x.AgentUri).ShouldBe(
            [..v2, agent("three", version: 2), agent("four", version: 2)], ignoreOrder: true);
        var p2 = pattern(2);
        exact.ShouldAllBe(x => x.Type == AgentRestrictionType.Paused &&
                               x.Id == AgentRestrictions.CompatibilityIdFor(p2, x.AgentUri));

        // An older leader's reading -- exact rows only -- pauses them
        var older = merged.AsReadByOlderNodes();
        v2.ShouldAllBe(x => older.IsPaused(x));
        older.IsPaused(agent("one")).ShouldBeFalse();
    }

    [Fact]
    public void a_stale_node_does_not_count()
    {
        var stale = nodeWith(2, false, agent("one", version: 2));
        stale.LastHealthCheck = DateTimeOffset.UtcNow.AddHours(-1);
        var nodes = new[] { nodeWith(1, true, agent("one", version: 2)), stale };

        var merged = new AgentRestrictions([]);
        var incoming = pause(pattern(2));
        merged.MergeChanges(incoming);

        AgentRestrictionPatternCompatibility.Apply(incoming, merged, nodes, [], DateTimeOffset.UtcNow.AddMinutes(-5))
            .CompatibilityRowsAdded.ShouldBe(0);
    }

    [Fact]
    public void an_agent_already_paused_on_its_own_gets_no_second_row()
    {
        var own = new AgentRestriction(Guid.NewGuid(), agent("one", version: 2), AgentRestrictionType.Paused, 0);
        var nodes = new[] { nodeWith(1, false, agent("one", version: 2), agent("two", version: 2)) };

        var merged = new AgentRestrictions([own]);
        var incoming = pause(pattern(2));
        merged.MergeChanges(incoming);

        AgentRestrictionPatternCompatibility.Apply(incoming, merged, nodes, []).CompatibilityRowsAdded.ShouldBe(1);
        merged.Current.Count(x => x.AgentUri == agent("one", version: 2)).ShouldBe(1);
    }

    [Fact]
    public void resuming_the_pattern_removes_only_the_rows_it_wrote()
    {
        var own = new AgentRestriction(Guid.NewGuid(), agent("one", version: 2), AgentRestrictionType.Paused, 0);
        var stored = new AgentRestrictions(
        [
            new AgentRestriction(Guid.NewGuid(), pattern(2), AgentRestrictionType.Paused, 0),
            own,
            new AgentRestriction(AgentRestrictions.CompatibilityIdFor(pattern(2), agent("two", version: 2)),
                agent("two", version: 2), AgentRestrictionType.Paused, 0),
            new AgentRestriction(AgentRestrictions.CompatibilityIdFor(pattern(2), agent("three", version: 2)),
                agent("three", version: 2), AgentRestrictionType.Paused, 0)
        ]);

        var incoming = resume(pattern(2));
        stored.MergeChanges(incoming);
        var result = AgentRestrictionPatternCompatibility.Apply(incoming, stored, [nodeWith(1, true)], []);

        result.CompatibilityRowsRemoved.ShouldBe(2);
        stored.FindChanges().ShouldAllBe(x => x.Type == AgentRestrictionType.None);
        stored.FindChanges().Select(x => x.AgentUri)
            .ShouldBe([pattern(2), agent("two", version: 2), agent("three", version: 2)], ignoreOrder: true);

        stored.IsPaused(agent("one", version: 2)).ShouldBeTrue();
        stored.IsPaused(agent("two", version: 2)).ShouldBeFalse();
    }

    [Fact]
    public async Task merge_and_persist_writes_the_pattern_and_the_exact_rows_in_one_batch()
    {
        var nodes = new[] { nodeWith(1, true, agent("one", version: 2)), nodeWith(2, false, agent("one", version: 2)) };
        var persistence = Substitute.For<INodeAgentPersistence>();
        persistence.LoadNodeAgentStateAsync(Arg.Any<CancellationToken>())
            .Returns(new NodeAgentState(nodes, new AgentRestrictions([])));

        IReadOnlyList<AgentRestriction>? persisted = null;
        persistence.PersistAgentRestrictionsAsync(Arg.Do<IReadOnlyList<AgentRestriction>>(x => persisted = x),
            Arg.Any<CancellationToken>()).Returns(Task.CompletedTask);

        var write = await AgentRestrictionPatternCompatibility.MergeAndPersistAsync(persistence, pause(pattern(2)),
            r => r, [], null, CancellationToken.None);

        await persistence.Received(1).PersistAgentRestrictionsAsync(Arg.Any<IReadOnlyList<AgentRestriction>>(),
            Arg.Any<CancellationToken>());
        persisted!.Select(x => x.AgentUri).ShouldBe([pattern(2), agent("one", version: 2)], ignoreOrder: true);
        write.Compatibility.CompatibilityRowsAdded.ShouldBe(1);
    }

    [Fact]
    public void a_pattern_pause_sends_each_live_node_one_batched_stop_for_the_agents_it_covers()
    {
        var options = new WolverineOptions { ApplicationAssembly = GetType().Assembly };
        options.Transports.NodeControlEndpoint = new FakeEndpoint(new Uri("fake://node1"), EndpointRole.System);
        options.Durability.Mode = DurabilityMode.Solo;
        options.Durability.DurabilityAgentEnabled = false;

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        runtime.DurabilitySettings.Returns(options.Durability);
        runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        var family = new WorkloadCluster.StaticHarnessFamily(EventSubscriptionAgentFamily.SchemeName,
            NodeWorkloads.Projections, (AssignmentGrid _, string _) => { });
        var controller = new NodeAgentController(runtime, Substitute.For<INodeAgentPersistence>(), [family],
            new WorkloadCluster.RecordingLogger(), CancellationToken.None);

        var self = nodeWith(1, true);
        self.NodeId = options.UniqueNodeId;
        self.ActiveAgents.Add(agent("one", version: 2));
        self.ActiveAgents.Add(agent("one"));

        var peer = nodeWith(2, true, agent("two", version: 2, tenant: "a"), agent("two"));
        peer.ControlUri = new Uri("fake://node2");

        var commands = controller.StopPausedAgentsOnEveryNode([self, peer],
            [new AgentRestriction(Guid.NewGuid(), pattern(2), AgentRestrictionType.Paused, 0)], AgentCommands.Empty);

        var batches = commands.OfType<StopRemoteAgents>().ToArray();
        batches.Select(x => x.Destination.NodeId).ShouldBe([self.NodeId, peer.NodeId], ignoreOrder: true);
        foreach (var batch in batches)
        {
            batch.AgentIds.ShouldBe([agent("one", version: 2), agent("two", version: 2, tenant: "a")], ignoreOrder: true);
        }

        commands.OfType<StopRemoteAgent>().ShouldBeEmpty();
    }

    private sealed class ReportsPatterns : IAgentFamilyPatterns
    {
        public string PatternScheme => "reports-all";
        public bool Covers(Uri pattern, Uri agentUri) => agentUri.Scheme == "reports";
    }
}

/// <summary>
///     The <c>agents</c> command's reading of what to pause or resume.
/// </summary>
public class agents_command_targets
{
    private static IServiceProvider servicesWith(params EventStoreIdentity[] stores)
    {
        var services = new ServiceCollection();
        foreach (var identity in stores)
        {
            var store = Substitute.For<IEventStore>();
            store.Identity.Returns(identity);
            services.AddSingleton(store);
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public void a_projection_name_in_the_only_store_is_a_version_pattern()
    {
        var input = new AgentsInput { Action = AgentsCommandAction.pause, Target = "Trips", VersionFlag = 2 };

        AgentsCommand.ResolveTarget(input, servicesWith(new EventStoreIdentity("main", "marten")))
            .ShouldBe(new Uri("event-subscriptions-version://marten/main/trips/all/v2"));
    }

    [Fact]
    public void the_store_flag_chooses_among_several_stores_by_name_or_identity()
    {
        var services = servicesWith(new EventStoreIdentity("main", "marten"), new EventStoreIdentity("other", "marten"));

        AgentsCommand.ResolveTarget(new AgentsInput { Target = "Trips", StoreFlag = "other", ShardKeyFlag = "Key" }, services)
            .ShouldBe(new Uri("event-subscriptions-version://marten/other/trips/key/v1"));

        AgentsCommand.ResolveTarget(new AgentsInput { Target = "Trips", StoreFlag = "main:marten" }, services)
            .ShouldBe(new Uri("event-subscriptions-version://marten/main/trips/all/v1"));

        // Ambiguous without it, and a store that does not exist matches nothing
        AgentsCommand.ResolveTarget(new AgentsInput { Target = "Trips" }, services).ShouldBeNull();
        AgentsCommand.ResolveTarget(new AgentsInput { Target = "Trips", StoreFlag = "missing" }, services).ShouldBeNull();
    }

    [Fact]
    public void a_uri_is_taken_as_it_is()
    {
        var uri = "event-subscriptions://marten/main/localhost.one/trips/all/v2";
        AgentsCommand.ResolveTarget(new AgentsInput { Target = uri }, servicesWith()).ShouldBe(new Uri(uri));
    }
}
