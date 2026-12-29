using System.Diagnostics;
using ActorTests.Backends;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;

namespace ActorTests.Specs.TwoNodes;

// GH-7059. A node says what it is with labels (opts.Durability.NodeLabels), an actor type's own topology can be kept to
// the nodes with a label (OnlyOnNodesWith), and an operator can pin a slot to a label instead of a node number, so the
// pin outlasts the node restarting under a new number

public record StartImport([property: SagaIdentity] Guid ImportId);

/// <summary>An import, the heavy work only the nodes labelled "imports" may run</summary>
[WolverineIgnore]
[Actor("import")]
public class Importer : Actor
{
    public Guid Id { get; set; }

    public static Importer Start(StartImport command) => new() { Id = command.ImportId };
}

/// <summary>
///     A cluster of nodes of one application, started one by one with the labels each specification gives them: beacons on
///     2 slots that may run on any node, and imports on 4 slots of their own, kept to the nodes labelled "imports"
/// </summary>
public class LabelledClusterSpecHost : IAsyncLifetime
{
    private const string Schema = "actor_specs_labelled_nodes";
    public const int ImportSlots = 4;

    private static readonly PostgresqlActors Backend = new();
    private readonly Dictionary<string, IHost> _nodes = new();

    public IHost Node(string name) =>
        _nodes.TryGetValue(name, out var host) ? host : throw new InvalidOperationException($"Node {name} is not running");

    public IReadOnlyCollection<string> Running => _nodes.Keys;

    internal static ActorSlot[] ImportSlotsOwnedBy(IHost node) =>
        node.GetRuntime().ActorRuntime()!.AllSlots()
            .Where(x => x.IsOwned && x.External.EndpointName.StartsWith("imports", StringComparison.OrdinalIgnoreCase))
            .ToArray();

    internal static ActorSlot[] BeaconSlotsOf(IHost node) =>
        node.GetRuntime().ActorRuntime()!.AllSlots()
            .Where(x => x.External.EndpointName.StartsWith("beacons", StringComparison.OrdinalIgnoreCase))
            .OrderBy(x => x.Index)
            .ToArray();

    public async ValueTask InitializeAsync()
    {
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");
    }

    public async Task StartAsync(string name, params string[] labels)
    {
        _nodes[name] = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ActorSpecsLabelledNodes";
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                // What this node is
                opts.Durability.NodeLabels.AddRange(labels);

                opts.Discovery.DisableConventionalDiscovery().IncludeType<Beacon>().IncludeType<Importer>();
                opts.Services.AddSingleton(new SpecNode(name));

                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<Beacon>();
                opts.AddSagaType<Importer>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "beacons", 2));

                    #region sample_actor_slots_only_on_labelled_nodes

                    actors.ForActor<Importer>(x => x
                        .GlobalPartitioned(t => t.UseShardedPostgresqlQueues("imports", ImportSlots))
                        .OnlyOnNodesWith("imports"));

                    #endregion

                    actors.ReminderPollingTime = 1.Hours();
                });

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    /// <summary>The node stops cleanly, as it does when its process is shut down</summary>
    public async Task StopAsync(string name)
    {
        var host = Node(name);
        _nodes.Remove(name);

        await host.StopAsync();
        host.Dispose();
    }

    /// <summary>The grid of the node leading the cluster now, from its last assignment evaluation</summary>
    public AssignmentGrid? LeadersGrid()
    {
        foreach (var host in _nodes.Values)
        {
            var controller = host.GetRuntime().NodeController;
            if (controller is { IsLeader: true }) return controller.LastAssignments;
        }

        return null;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var name in _nodes.Keys.Reverse().ToArray()) await StopAsync(name);
    }
}

/// <summary>The steps of the specifications about labelled nodes</summary>
public abstract class LabelledNodesSpec(LabelledClusterSpecHost app)
{
    protected readonly LabelledClusterSpecHost App = app;

    private static readonly TimeSpan Settles = 60.Seconds();

    // ---- arrange and act --------------------------------------------------------------------

    private Task startAsync(string node, string labels) =>
        App.StartAsync(node, labels == "nothing" ? [] : labels.Split(',', StringSplitOptions.TrimEntries));

    [Given("node {node} has started, labelled {labels}")]
    public Task GivenNodeStarted(string node, string labels) => startAsync(node, labels);

    [When("node {node} starts, labelled {labels}")]
    public Task WhenNodeStarts(string node, string labels) => startAsync(node, labels);

    [Given("node {node} has stopped")]
    public Task GivenNodeStopped(string node) => App.StopAsync(node);

    [When("node {node} stops")]
    public Task WhenNodeStops(string node) => App.StopAsync(node);

    [Given("an operator has pinned beacon slot {index} to the nodes labelled {label}")]
    public async Task GivenPinnedToLabel(int index, string label)
    {
        var host = App.Node(App.Running.First());
        var slot = LabelledClusterSpecHost.BeaconSlotsOf(host)[index];

        var restrictions = new AgentRestrictions([]);
        restrictions.PinAgentToNodeLabel(ExclusiveListenerAgent.AgentUriFor(slot.External), label);
        await host.GetRuntime().Agents.ApplyRestrictionsAsync(restrictions, CancellationToken.None);
    }

    [Given("node {node} owns {count} of the 4 import slots")]
    public Task GivenOwnsImportSlots(string node, int count) => ThenOwnsImportSlots(node, count);

    [Given("node {node} owns beacon slot {index}")]
    public Task GivenOwnsBeaconSlot(string node, int index) => ThenOwnsBeaconSlot(node, index);

    [Given("the leader reports {count} slots that no live node labelled {label} can run")]
    public Task GivenReported(int count, string label) => ThenReported(count, label);

    // ---- assert ----------------------------------------------------------------------------

    [Then("node {node} owns {count} of the 4 import slots")]
    public Task ThenOwnsImportSlots(string node, int count) =>
        SpecAssert.EventuallyAsync($"import slots owned by node {node}",
            () => LabelledClusterSpecHost.ImportSlotsOwnedBy(App.Node(node)).Length, count, timeout: Settles);

    [Then("node {node} owns beacon slot {index}")]
    public Task ThenOwnsBeaconSlot(string node, int index) =>
        SpecAssert.EventuallyAsync($"node {node} owns beacon slot {index}",
            () => LabelledClusterSpecHost.BeaconSlotsOf(App.Node(node))[index].IsOwned, true, timeout: Settles);

    [Then("the leader reports {count} slots that no live node labelled {label} can run")]
    public Task ThenReported(int count, string label) =>
        SpecAssert.EventuallyAsync("slots waiting for a labelled node",
            () => App.LeadersGrid()?.AllAgents.Count(x =>
                x.UnplacedReason == UnplacedReason.NoNodeWithLabels && x.RequiredNodeLabels.Contains(label)) ?? -1,
            count, timeout: Settles);

    [Then("beacon slot {index} is still pinned to the nodes labelled {label}")]
    public async Task ThenStillPinned(int index, string label)
    {
        var host = App.Node(App.Running.First());
        var slot = LabelledClusterSpecHost.BeaconSlotsOf(host)[index];
        var state = await host.GetRuntime().Storage.Nodes.LoadNodeAgentStateAsync(CancellationToken.None);
        var restrictions = state.Restrictions;

        SpecAssert.Check("the pin",
            restrictions.LabelPins().Any(x => x.AgentUri == ExclusiveListenerAgent.AgentUriFor(slot.External) && x.Label == label),
            true);
    }
}

[BobcatFeature("Slots kept to the nodes with a label")]
[BobcatRule("A topology's slots run only on the nodes that carry its labels")]
public class slots_kept_to_the_nodes_with_a_label : LabelledNodesSpec, IClassFixture<LabelledClusterSpecHost>
{
    public slots_kept_to_the_nodes_with_a_label(LabelledClusterSpecHost app) : base(app)
    {
    }

    [BobcatSpec]
    public async Task the_import_slots_all_run_on_the_one_node_labelled_for_imports()
    {
        await GivenNodeStarted("one", "imports");
        await GivenNodeStarted("two", "nothing");

        await WhenNodeStarts("three", "nothing");

        await ThenOwnsImportSlots("one", 4);
        await ThenOwnsImportSlots("two", 0);
        await ThenOwnsImportSlots("three", 0);
    }
}

[BobcatFeature("Slots kept to the nodes with a label, when no such node is alive")]
[BobcatRule("With no live node carrying a topology's labels, its slots stay unassigned, and that is reported")]
public class no_live_node_carries_the_label : LabelledNodesSpec, IClassFixture<LabelledClusterSpecHost>
{
    public no_live_node_carries_the_label(LabelledClusterSpecHost app) : base(app)
    {
    }

    [BobcatSpec]
    public async Task with_no_labelled_node_alive_the_slots_stay_unassigned_and_that_is_reported()
    {
        await GivenNodeStarted("one", "imports");
        await GivenNodeStarted("two", "nothing");
        await GivenOwnsImportSlots("one", 4);

        await WhenNodeStops("one");

        await ThenReported(4, "imports");
        await ThenOwnsImportSlots("two", 0);
    }
}

[BobcatFeature("Slots kept to the nodes with a label, when a labelled node joins")]
[BobcatRule("Slots waiting for a labelled node start on the first node with the labels that joins")]
public class a_labelled_node_joins : LabelledNodesSpec, IClassFixture<LabelledClusterSpecHost>
{
    public a_labelled_node_joins(LabelledClusterSpecHost app) : base(app)
    {
    }

    [BobcatSpec]
    public async Task the_slots_move_to_a_labelled_node_when_one_starts()
    {
        await GivenNodeStarted("one", "nothing");
        await GivenReported(4, "imports");

        await WhenNodeStarts("two", "imports");

        await ThenOwnsImportSlots("two", 4);
        await ThenOwnsImportSlots("one", 0);
    }
}

[BobcatFeature("A slot pinned to a node label")]
[BobcatRule("A slot pinned to a node label is owned by a node with that label, even after it restarts under a new number")]
public class a_slot_pinned_to_a_node_label : LabelledNodesSpec, IClassFixture<LabelledClusterSpecHost>
{
    public a_slot_pinned_to_a_node_label(LabelledClusterSpecHost app) : base(app)
    {
    }

    [BobcatSpec]
    public async Task a_pin_survives_its_node_restarting()
    {
        await GivenNodeStarted("one", "imports");
        await GivenNodeStarted("two", "big-disk");
        await GivenPinnedToLabel(1, "big-disk");
        await GivenOwnsBeaconSlot("two", 1);
        await GivenNodeStopped("two");
        await GivenReported(1, "big-disk");

        await WhenNodeStarts("two", "big-disk");

        await ThenOwnsBeaconSlot("two", 1);
        await ThenStillPinned(1, "big-disk");
    }
}
