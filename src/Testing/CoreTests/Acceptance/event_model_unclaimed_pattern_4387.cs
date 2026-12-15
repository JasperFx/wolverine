using JasperFx.Descriptors;
using Wolverine.Configuration;
using Wolverine.Persistence.EventSourcing;
using JasperFx.Events.EventModeling;
using Wolverine.Configuration.EventModeling;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModel4387;

// GH-4387 left a message handler's pattern unclaimed, because an inbound message is a Command or an Automation
// depending on WHY it arrived, and promoted it to Automation when another slice produced its message. GH-6553
// replaced both: with nothing declared a message handler is a Command, Automation is only ever declared, and a
// pattern the declared model gives a slice wins over the derived one in the alignment ahead of the merge
// (EventModelSliceAlignment.AlignDeclaredPatterns), so it neither loses to the code nor raises a disagreement.
public class unclaimed_pattern_for_message_handlers_4387
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    [Fact]
    public void a_message_handler_is_a_command_by_default()
    {
        EventModelRoles.ForHandlerChain(chainFor<ProposeHomeCheckAppointmentHandler>(
            x => ProposeHomeCheckAppointmentHandler.Handle(null!))).Pattern.ShouldBe(SlicePattern.Command);
    }

    [Fact]
    public void a_declared_automation_survives_the_merge_instead_of_disagreeing_with_the_code()
    {
        var derived = EventModelRoles.ForHandlerChain(chainFor<ProposeHomeCheckAppointmentHandler>(
            x => ProposeHomeCheckAppointmentHandler.Handle(null!))).WithProvenance(EventModelProvenance.Derived);

        var board = (EventModelSliceDescriptor.Named(derived.Name) with
        {
            Pattern = SlicePattern.Automation
        }).WithProvenance(EventModelProvenance.Declared);

        // GH-6553: the code now says Command, and the declared Automation still wins, through the alignment
        var aligned = EventModelSliceAlignment.AlignDeclaredPatterns([
            new EventModelDescriptor("app", [board]),
            new EventModelDescriptor("app", [derived])
        ]);
        var merged = aligned[0].Slices.Single().Merge(aligned[1].Slices.Single());

        merged.Pattern.ShouldBe(SlicePattern.Automation);
        merged.Hotspots.ShouldNotContain(x => x.Origin == HotspotOrigin.SourceDisagreement);
    }

    [Fact]
    public void a_message_another_slice_emits_is_still_a_command()
    {
        // GH-6553: another slice producing the message is no longer evidence of an Automation
        var propose = EventModelRoles.ForHandlerChain(chainFor<ProposeHomeCheckAppointmentHandler>(
            x => ProposeHomeCheckAppointmentHandler.Handle(null!)));

        var react = EventModelSliceDescriptor.Named("react") with
        {
            CommandType = TypeDescriptor.For(typeof(HomeCheckAppointmentProposed)),
            TriggerKind = TriggerKind.MessageHandler
        };

        var model = WolverineEventModelSource.FinishModel(
            new EventModelDescriptor("app", new[] { propose, react }));

        // the hand-built slice declared no pattern, and nothing promotes it
        model.Slices.Single(x => x.Name == "react").Pattern.ShouldBeNull();
        model.Slices.Single(x => x.Name == nameof(HomeCheckAssignmentAccepted)).Pattern.ShouldBe(SlicePattern.Command);
    }

    [Fact]
    public void a_cascaded_message_leaves_its_handler_a_command()
    {
        // The shape of most Wolverine services, and of the Quickstart sample: no event sourcing at
        // all, one handler returning a message another handler picks up. Every slice is a Command.
        var create = EventModelRoles.ForHandlerChain(chainFor<CreateIssueHandler>(
            x => CreateIssueHandler.Handle(null!)));
        create.PublishedMessages.Select(x => x.Name).ShouldBe(new[] { nameof(IssueCreated) });

        var react = EventModelRoles.ForHandlerChain(chainFor<IssueCreatedHandler>(
            x => IssueCreatedHandler.Handle(null!)));
        react.Pattern.ShouldBe(SlicePattern.Command);

        var model = WolverineEventModelSource.FinishModel(
            new EventModelDescriptor("app", new[] { create, react }));

        model.Slices.Single(x => x.Name == nameof(IssueCreated)).Pattern.ShouldBe(SlicePattern.Command);
        model.Slices.Single(x => x.Name == nameof(CreateIssue)).Pattern.ShouldBe(SlicePattern.Command);
    }

    [Fact]
    public void a_slice_that_republishes_what_it_handles_is_a_command()
    {
        var loop = EventModelRoles.ForHandlerChain(chainFor<EchoHandler>(x => EchoHandler.Handle(null!)));

        var model = WolverineEventModelSource.FinishModel(
            new EventModelDescriptor("app", new[] { loop }));

        model.Slices.Single().Pattern.ShouldBe(SlicePattern.Command);
    }

    [Fact]
    public void an_http_route_is_not_promoted_just_because_a_handler_also_cascades_its_request()
    {
        // A person invoking a route has not been turned into an automation by something elsewhere
        // cascading the same message
        var create = EventModelRoles.ForHandlerChain(chainFor<CreateIssueHandler>(
            x => CreateIssueHandler.Handle(null!)));

        var route = EventModelSliceDescriptor.Named(nameof(IssueCreated)) with
        {
            CommandType = TypeDescriptor.For(typeof(IssueCreated)),
            TriggerKind = TriggerKind.Http,
            Pattern = SlicePattern.Command
        };

        var model = WolverineEventModelSource.FinishModel(
            new EventModelDescriptor("app", new[] { create, route }));

        model.Slices.Single(x => x.TriggerKind == TriggerKind.Http).Pattern.ShouldBe(SlicePattern.Command);
    }

    [Fact]
    public void a_scheduled_slice_is_a_command_unless_declared()
    {
        // GH-6553: Automation is never inferred, not even from a TimeoutMessage trigger. The trigger kind still says
        // the scheduler fires it.
        var slice = EventModelRoles.ForHandlerChain(chainFor<SweepStaleAppointmentsHandler>(
            x => SweepStaleAppointmentsHandler.Handle(null!)));

        slice.Pattern.ShouldBe(SlicePattern.Command);
        slice.TriggerKind.ShouldBe(TriggerKind.JobScheduler);
    }

    [Fact]
    public void a_grpc_rpc_is_an_inbound_request_somebody_made_so_it_is_a_command()
    {
        var slice = EventModelRoles.ForHandlerChain(chainFor<ProposeHomeCheckAppointmentHandler>(
            x => ProposeHomeCheckAppointmentHandler.Handle(null!)));

        var manifest = new StubGrpcManifest(new GrpcEndpointDescriptor("Appointments", "Propose",
            typeof(HomeCheckAssignmentAccepted), null, typeof(ProposeHomeCheckAppointmentHandler),
            GrpcServiceDiscoveryMode.CodeFirst, GrpcRpcStreamKind.Unary));

        var applied = WolverineEventModelSource.ApplyGrpcTriggers(
            new EventModelDescriptor("app", new[] { slice }), manifest);

        applied.Slices.Single().Pattern.ShouldBe(SlicePattern.Command);
    }

    private sealed class StubGrpcManifest(params GrpcEndpointDescriptor[] endpoints) : IGrpcEndpointManifest
    {
        public IReadOnlyList<GrpcEndpointDescriptor> Endpoints { get; } = endpoints;
    }
}

#region sample types for GH-4387

public record HomeCheckAssignmentAccepted(Guid Id);

public record HomeCheckAppointmentProposed(Guid Id);

public record AppointmentSweepDue(Guid Id) : TimeoutMessage(TimeSpan.FromHours(1));

public class ProposeHomeCheckAppointmentHandler
{
    [Emits(typeof(HomeCheckAppointmentProposed))]
    public static void Handle(HomeCheckAssignmentAccepted trigger)
    {
    }
}

public class SweepStaleAppointmentsHandler
{
    public static void Handle(AppointmentSweepDue due)
    {
    }
}

public record CreateIssue(string Title);

public record IssueCreated(Guid Id);

public record Echo(string Text);

public class CreateIssueHandler
{
    public static IssueCreated Handle(CreateIssue command) => new(Guid.NewGuid());
}

public class IssueCreatedHandler
{
    public static void Handle(IssueCreated created)
    {
    }
}

public class EchoHandler
{
    public static Echo Handle(Echo echo) => echo;
}

#endregion
