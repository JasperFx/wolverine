using Shouldly;
using Wolverine;
using Wolverine.Runtime.Agents;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     GH-7059. Node labels (<see cref="DurabilitySettings.NodeLabels" />): the marker a node publishes, a scheme's agents
///     kept to the labelled nodes (<see cref="AssignmentGrid.DistributeEvenlyOnNodesWith" />), and a pin that names a label
///     instead of a node number, so it survives the node restarting under a new number.
/// </summary>
public class node_labels_and_label_pins_7059
{
    private const string Scheme = "wolverine-listener";

    private static readonly Uri Import1 = new("wolverine-listener://postgresql/imports1");
    private static readonly Uri Import2 = new("wolverine-listener://postgresql/imports2");
    private static readonly Uri Import3 = new("wolverine-listener://postgresql/imports3");
    private static readonly Uri Import4 = new("wolverine-listener://postgresql/imports4");
    private static readonly Uri Orders1 = new("wolverine-listener://postgresql/orders1");
    private static readonly Uri Orders2 = new("wolverine-listener://postgresql/orders2");
    private static readonly Uri Orders3 = new("wolverine-listener://postgresql/orders3");

    private static readonly Uri[] Imports = [Import1, Import2, Import3, Import4];
    private static readonly Uri[] Everything = [Import1, Import2, Import3, Import4, Orders1, Orders2, Orders3];

    private static bool isImport(Uri uri) => Imports.Contains(uri);

    private static AssignmentGrid.Node nodeWith(AssignmentGrid grid, int number, params string[] labels)
    {
        return grid.WithNode(number, Guid.NewGuid())
            .HasCapabilities(Everything.Concat(labels.Select(NodeAgentController.LabelMarkerFor)));
    }

    private static void distribute(AssignmentGrid grid)
    {
        // What ExclusiveListenerFamily does for a topology kept to the "imports" nodes
        grid.DistributeEvenly(Scheme, uri => !isImport(uri));
        grid.DistributeEvenlyOnNodesWith(Scheme, isImport, ["imports"]);
    }

    [Fact]
    public void the_marker_reads_the_way_a_person_would_write_it()
    {
        NodeAgentController.LabelMarkerFor("Imports ").ShouldBe(new Uri("wolverine://node-label/imports"));
        NodeAgentController.LabelsOf([new Uri("wolverine://node-label/imports"), new Uri("wolverine://node-label/big-disk")])
            .ShouldBe(["big-disk", "imports"]);
    }

    [Fact]
    public void the_marker_is_a_node_marker_not_an_agent()
    {
        NodeAgentController.IsNodeMarker(NodeAgentController.LabelMarkerFor("imports")).ShouldBeTrue();
    }

    [Fact]
    public void a_node_advertises_one_marker_per_label()
    {
        var settings = new DurabilitySettings();
        settings.NodeLabels.Add("imports");
        settings.NodeLabels.Add("Big-Disk");
        settings.NodeLabels.Add("IMPORTS");

        var capabilities = NodeAgentController.BuildCapabilities(settings, []);

        capabilities.ShouldContain(new Uri("wolverine://node-label/imports"));
        capabilities.ShouldContain(new Uri("wolverine://node-label/big-disk"));
        capabilities.Count(x => x.Host == NodeAgentController.LabelMarkerHost).ShouldBe(2);

        var node = new WolverineNode();
        node.Capabilities.AddRange(capabilities);
        node.Labels.ShouldBe(["big-disk", "imports"]);
    }

    [Fact]
    public void a_node_with_no_labels_advertises_no_label_marker()
    {
        NodeAgentController.BuildCapabilities(new DurabilitySettings(), [])
            .ShouldNotContain(x => x.Host == NodeAgentController.LabelMarkerHost);
    }

    [Fact]
    public void the_labelled_slots_all_go_to_the_one_labelled_node()
    {
        var grid = new AssignmentGrid().WithAgents(Everything);
        var first = nodeWith(grid, 1, "imports");
        var second = nodeWith(grid, 2);
        var third = nodeWith(grid, 3);

        distribute(grid);

        foreach (var import in Imports)
        {
            grid.AgentFor(import).AssignedNode.ShouldBe(first);
            grid.AgentFor(import).RequiredNodeLabels.ShouldBe(["imports"]);
        }

        // The others are spread as always, over every node
        grid.AgentFor(Orders1).AssignedNode.ShouldNotBeNull();
        grid.AgentFor(Orders2).AssignedNode.ShouldNotBeNull();
        grid.AgentFor(Orders3).AssignedNode.ShouldNotBeNull();
        second.Agents.Concat(third.Agents).ShouldNotContain(x => isImport(x.Uri));
    }

    [Fact]
    public void a_labelled_slot_on_a_node_without_the_label_moves_to_one_with_it()
    {
        var grid = new AssignmentGrid();
        var first = nodeWith(grid, 1, "imports");
        var second = nodeWith(grid, 2).Running(Import1, Import2);
        grid.WithAgents(Everything);

        distribute(grid);

        grid.AgentFor(Import1).AssignedNode.ShouldBe(first);
        grid.AgentFor(Import2).AssignedNode.ShouldBe(first);
        second.Agents.ShouldNotContain(x => isImport(x.Uri));
    }

    [Fact]
    public void with_no_labelled_node_alive_the_slots_stay_unassigned_and_say_why()
    {
        var grid = new AssignmentGrid();
        nodeWith(grid, 2).Running(Import1, Import2);
        nodeWith(grid, 3).Running(Import3, Import4);
        grid.WithAgents(Everything);

        distribute(grid);

        foreach (var import in Imports)
        {
            var agent = grid.AgentFor(import);
            agent.AssignedNode.ShouldBeNull();
            agent.UnplacedReason.ShouldBe(UnplacedReason.NoNodeWithLabels);
            agent.RequiredNodeLabels.ShouldBe(["imports"]);
        }

        // The rest of the scheme is untouched by the labelled pass
        grid.AgentFor(Orders1).AssignedNode.ShouldNotBeNull();
    }

    [Fact]
    public void two_labelled_nodes_share_the_labelled_slots_evenly()
    {
        var grid = new AssignmentGrid().WithAgents(Everything);
        var first = nodeWith(grid, 1, "imports");
        nodeWith(grid, 2);
        var third = nodeWith(grid, 3, "imports", "big-disk");

        distribute(grid);

        first.Agents.Count(x => isImport(x.Uri)).ShouldBe(2);
        third.Agents.Count(x => isImport(x.Uri)).ShouldBe(2);
    }

    [Fact]
    public void a_node_needs_every_label_the_topology_names()
    {
        var grid = new AssignmentGrid().WithAgents(Everything);
        nodeWith(grid, 1, "imports");
        var second = nodeWith(grid, 2, "imports", "gpu");

        grid.DistributeEvenlyOnNodesWith(Scheme, isImport, ["gpu", "imports"]);

        foreach (var import in Imports)
        {
            grid.AgentFor(import).AssignedNode.ShouldBe(second);
        }
    }

    [Fact]
    public void a_steady_grid_issues_no_commands()
    {
        var grid = new AssignmentGrid();
        nodeWith(grid, 1, "imports").Running([..Imports, Orders1]);
        nodeWith(grid, 2).Running(Orders2);
        nodeWith(grid, 3).Running(Orders3);
        grid.WithAgents(Everything);

        distribute(grid);

        grid.AllAgents.ShouldAllBe(x => x.AssignedNode == x.OriginalNode);
    }

    [Fact]
    public void an_operators_pin_to_a_node_number_outranks_the_labels()
    {
        var grid = new AssignmentGrid().WithAgents(Everything);
        nodeWith(grid, 1, "imports");
        var second = nodeWith(grid, 2);

        var restrictions = new AgentRestrictions([]);
        restrictions.PinAgent(Import1, 2);
        grid.ApplyRestrictions(restrictions);

        distribute(grid);

        grid.AgentFor(Import1).AssignedNode.ShouldBe(second);
        grid.AgentFor(Import1).IsPinned.ShouldBeTrue();
    }

    [Fact]
    public void a_pin_to_a_label_places_the_agent_on_the_labelled_node()
    {
        var grid = new AssignmentGrid().WithAgents(Everything);
        nodeWith(grid, 1);
        nodeWith(grid, 2);
        var third = nodeWith(grid, 3, "big-disk");

        var restrictions = new AgentRestrictions([]);
        restrictions.PinAgentToNodeLabel(Orders1, "big-disk");
        grid.ApplyRestrictions(restrictions);
        grid.DistributeEvenly(Scheme);

        grid.AgentFor(Orders1).AssignedNode.ShouldBe(third);
        grid.AgentFor(Orders1).IsPinned.ShouldBeTrue();
    }

    [Fact]
    public void a_pin_to_a_label_survives_its_node_restarting_under_a_new_number()
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PinAgentToNodeLabel(Orders1, "big-disk");

        // Before the restart: node 3 carries the label
        var before = new AssignmentGrid().WithAgents(Everything);
        nodeWith(before, 1);
        nodeWith(before, 2);
        nodeWith(before, 3, "big-disk");
        before.ApplyRestrictions(restrictions);
        before.AgentFor(Orders1).AssignedNode!.AssignedId.ShouldBe(3);

        // While it restarts, no live node carries the label: the agent waits, and the pin is kept
        var during = new AssignmentGrid();
        nodeWith(during, 1).Running(Orders1);
        nodeWith(during, 2);
        during.WithAgents(Everything);
        during.ApplyRestrictions(restrictions);
        during.DistributeEvenly(Scheme);

        during.AgentFor(Orders1).AssignedNode.ShouldBeNull();
        during.AgentFor(Orders1).UnplacedReason.ShouldBe(UnplacedReason.NoNodeWithLabels);
        restrictions.LabelPins().ShouldBe([new NodeLabelPin(Orders1, "big-disk")]);

        // It rejoins as node 7, with the same label
        var after = new AssignmentGrid().WithAgents(Everything);
        nodeWith(after, 1);
        nodeWith(after, 2);
        var rejoined = nodeWith(after, 7, "big-disk");
        after.ApplyRestrictions(restrictions);
        after.DistributeEvenly(Scheme);

        after.AgentFor(Orders1).AssignedNode.ShouldBe(rejoined);
        after.AgentFor(Orders1).IsPinned.ShouldBeTrue();
        restrictions.LabelPins().ShouldBe([new NodeLabelPin(Orders1, "big-disk")]);
    }

    [Fact]
    public void a_pin_to_a_node_number_is_dropped_when_its_node_number_is_gone()
    {
        // What GH-7059 is about: the existing pin does not survive, and is left alone
        var restrictions = new AgentRestrictions([]);
        restrictions.PinAgent(Orders1, 3);

        var after = new AssignmentGrid().WithAgents(Everything);
        nodeWith(after, 1);
        nodeWith(after, 7);
        after.ApplyRestrictions(restrictions);

        restrictions.Pins().ShouldBeEmpty();
    }

    [Fact]
    public void a_labelled_pin_stays_where_it_is_when_its_node_carries_the_label()
    {
        var grid = new AssignmentGrid();
        nodeWith(grid, 1, "big-disk");
        var second = nodeWith(grid, 2, "big-disk").Running(Orders1);
        grid.WithAgents(Everything);

        var restrictions = new AgentRestrictions([]);
        restrictions.PinAgentToNodeLabel(Orders1, "big-disk");
        grid.ApplyRestrictions(restrictions);

        grid.AgentFor(Orders1).AssignedNode.ShouldBe(second);
    }

    [Fact]
    public void the_kinds_of_pin_replace_each_other()
    {
        var restrictions = new AgentRestrictions([]);

        restrictions.PinAgent(Orders1, 3);
        restrictions.PinAgentToNodeLabel(Orders1, "big-disk");
        restrictions.Pins().ShouldBeEmpty();
        restrictions.LabelPins().ShouldBe([new NodeLabelPin(Orders1, "big-disk")]);

        restrictions.PinAgentToNodeLabel(Orders1, "imports");
        restrictions.LabelPins().ShouldBe([new NodeLabelPin(Orders1, "imports")]);

        restrictions.PinAgent(Orders1, 2);
        restrictions.LabelPins().ShouldBeEmpty();
        restrictions.Pins().Single().NodeNumber.ShouldBe(2);

        restrictions.PinAgentToNodeLabel(Orders1, "imports");
        restrictions.RemovePin(Orders1);
        restrictions.LabelPins().ShouldBeEmpty();
        restrictions.Pins().ShouldBeEmpty();
    }

    [Fact]
    public void a_label_pin_round_trips_through_a_stored_row()
    {
        var restrictions = new AgentRestrictions([]);
        restrictions.PinAgentToNodeLabel(Orders1, "big-disk");
        var row = restrictions.Current.Single();

        row.Type.ShouldBe(AgentRestrictionType.PinnedToLabel);

        // What every store writes and reads back: the URI, the type's name and the node number
        var read = AgentRestriction.TryRead(row.Id, row.AgentUri.ToString(), row.Type.ToString(), row.NodeNumber)!;
        new AgentRestrictions([read]).LabelPins().ShouldBe([new NodeLabelPin(Orders1, "big-disk")]);
    }

    [Fact]
    public void a_label_pin_merges_in_and_out()
    {
        var stored = new AgentRestrictions([]);

        var change = new AgentRestrictions([]);
        change.PinAgentToNodeLabel(Orders1, "big-disk");
        stored.MergeChanges(change);
        stored.LabelPins().ShouldBe([new NodeLabelPin(Orders1, "big-disk")]);

        var removal = new AgentRestrictions(stored.Current.ToArray());
        removal.RemovePin(Orders1);
        var merged = new AgentRestrictions(stored.Current.ToArray());
        merged.MergeChanges(new AgentRestrictions(removal.FindChanges().ToArray()));
        merged.LabelPins().ShouldBeEmpty();
    }
}
