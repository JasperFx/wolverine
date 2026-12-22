using CoreTests.Acceptance.EventModel4832;
using CoreTests.Acceptance.EventModel6714;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6728Scaffold;

// GH-6728 (jasperfx#1445): a declared read that names its events, .ByTag<TTag>(...).Of<E1, E2>(), is the boundary the
// scaffold writes. Load narrows each tag to exactly that set with AndEventsOfType, with no TODO, and the
// [BoundaryAggregate] decider gets Apply methods for those events alone -- the declared narrowing wins over GH-6714's
// rule (what the slice appends, what its examples arrange, what the decider applies already).
public class event_model_scaffold_declared_boundary_6728
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Hotel").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_dcb_gaps_6714).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_dcb_gaps_6714).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions { RootNamespace = "Hotel", ResolveType = resolve, WolverineHttp = false });

    private static string fileOf(ScaffoldPlan plan, string name)
        => plan.Files.Single(x => x.RelativePath == Path.Combine("Features", name + ".cs")).Code.ReplaceLineEndings("\n");

    // What puts each event on the room's, the guest's and the booking's tags
    private static void hotel(EventModelBuilder m)
    {
        m.Command("AddRoom").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("AddRoomDecision").ByTag<RoomNumber>("RoomNumber").Emits<RoomAdded>().TaggedBy<RoomNumber>();
        m.Command("Register").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("RegistrationDecision").ByTag<GuestEmail>("Email").Emits<Registered>().TaggedBy<GuestEmail>();
        m.Command("ReadyRoom").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("ReadyRoomDecision").ByTag<RoomNumber>("RoomNumber").Emits<RoomReadied>().TaggedBy<RoomNumber>();
        m.Command("RollAvailability").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("RollAvailabilityDecision").ByTag<RoomNumber>("RoomNumber").Emits<AvailabilityRolled>().TaggedBy<RoomNumber>();
        m.Command("CheckOut").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("CheckOutDecision").ByTag<BookingId>("BookingId")
            .Emits<CheckedOut>().TaggedBy<BookingId>().TaggedBy<RoomNumber>().TaggedBy<GuestEmail>();
    }

    private static EventModelDescriptor narrowed() => declared(m =>
    {
        hotel(m);
        m.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides("BookRoomDecision")
            .ByTag<RoomNumber>(nameof(BookRoom.RoomNumber)).Of<RoomAdded, RoomBooked, CheckedOut>()
            .ByTag<GuestEmail>(nameof(BookRoom.Email)).Of<Registered>()
            .Emits<RoomBooked>().TaggedBy<BookingId>().TaggedBy<RoomNumber>();
    });

    [Fact]
    public void load_narrows_each_tag_to_exactly_the_declared_events()
    {
        var result = plan(narrowed());
        var code = fileOf(result, nameof(BookRoom));

        code.ShouldContain("""
                   return EventTagQuery
                       .For(command.RoomNumber).AndEventsOfType<RoomAdded, RoomBooked, CheckedOut>()
                       .Or(command.Email).AndEventsOfType<Registered>();
           """.ReplaceLineEndings("\n"));

        // The declaration said it all, so there is nothing left out for a TODO to name
        code.ShouldNotContain("TODO: the events this boundary reads");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void the_decider_folds_exactly_the_declared_events()
    {
        var decider = fileOf(plan(narrowed()), "BookRoomDecision");

        // GH-6748: the source generator infers it a boundary model from its [DcbModel] use
        decider.ShouldContain("public class BookRoomDecision");
        decider.ShouldNotContain("[BoundaryAggregate]");
        foreach (var read in new[] { nameof(RoomAdded), nameof(RoomBooked), nameof(CheckedOut), nameof(Registered) })
        {
            decider.ShouldContain($"public void Apply({read} e)");
        }

        decider.ShouldNotContain("Apply(RoomReadied e)");
        decider.ShouldNotContain("Apply(AvailabilityRolled e)");
    }

    [Fact]
    public void the_declared_narrowing_wins_over_what_the_slice_appends()
    {
        // GH-6714's rule would read RoomBooked, which the slice appends. The declaration names the room's addition and
        // the checkouts only, so that is the boundary, and the decider has no Apply for the event it never reads
        var result = plan(declared(m =>
        {
            hotel(m);
            m.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides("BookRoomDecision")
                .ByTag<RoomNumber>(nameof(BookRoom.RoomNumber)).Of<RoomAdded, CheckedOut>()
                .Emits<RoomBooked>().TaggedBy<BookingId>().TaggedBy<RoomNumber>();
        }));

        fileOf(result, nameof(BookRoom)).ShouldContain(".For(command.RoomNumber).AndEventsOfType<RoomAdded, CheckedOut>()");

        var decider = fileOf(result, "BookRoomDecision");
        decider.ShouldContain("public void Apply(RoomAdded e)");
        decider.ShouldContain("public void Apply(CheckedOut e)");
        decider.ShouldNotContain("Apply(RoomBooked e)");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void a_tag_with_no_declared_events_keeps_the_6714_narrowing_and_its_todo()
    {
        var result = plan(declared(m =>
        {
            hotel(m);
            m.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides("BookRoomDecision")
                .ByTag<RoomNumber>(nameof(BookRoom.RoomNumber)).Of<RoomAdded, RoomBooked, CheckedOut>()
                .ByTag<GuestEmail>(nameof(BookRoom.Email))
                .Emits<RoomBooked>().TaggedBy<BookingId>().TaggedBy<RoomNumber>();
        }));

        var code = fileOf(result, nameof(BookRoom));
        code.ShouldContain(".For(command.RoomNumber).AndEventsOfType<RoomAdded, RoomBooked, CheckedOut>()");

        // The guest's tag declares nothing: RoomBooked does not carry it, so it reads every event that does, and the
        // TODO says so and how to declare them
        code.ShouldContain(".Or(command.Email);");
        var todo = string.Join(" ", code.Split('\n').Where(x => x.TrimStart().StartsWith("//")).Select(x => x.Trim()[2..].Trim()));
        todo.ShouldContain("declare them with .Decides<T>().ByTag<TTag>(...).Of<E1, E2>()");
        todo.ShouldContain("by GuestEmail, which reads every event carrying it until it is narrowed: Registered, CheckedOut");
        todo.ShouldNotContain("by RoomNumber");

        // With one tag undeclared, the decider still folds what the slice appends
        fileOf(result, "BookRoomDecision").ShouldContain("public void Apply(RoomBooked e)");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }
}
