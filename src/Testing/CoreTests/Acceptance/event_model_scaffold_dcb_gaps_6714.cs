using CoreTests.Acceptance.EventModel4832;
using JasperFx.Descriptors;
using JasperFx.Events.Aggregation;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6714;

// GH-6714: the DCB skeletons the Wolverine 7.2 rehearsal's HotelManagement take 2 fixed by hand. A6: each decider got an
// Apply for every event carrying its tags (BookRoomDecision got 9) and a Load with no AndEventsOfType, so a booking raced
// every roll and cleaning of the room. A7: the Apply methods went in with no [BoundaryAggregate], and the notice advised a
// live single-stream aggregation. The pending-spec halves are in Wolverine.Bobcat.EventModel.Tests' Bug_6714_dcb_scaffold_gaps
public class event_model_scaffold_dcb_gaps_6714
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

    private static ScaffoldPlan plan(EventModelDescriptor model, Action<SliceScaffoldOptions>? configure = null)
    {
        var options = new SliceScaffoldOptions { RootNamespace = "Hotel", ResolveType = resolve, WolverineHttp = false };
        configure?.Invoke(options);
        return SliceScaffolder.Plan(model, options);
    }

    private static string fileOf(ScaffoldPlan plan, string name)
        => plan.Files.Single(x => x.RelativePath == Path.Combine("Features", name + ".cs")).Code.ReplaceLineEndings("\n");

    private static IReadOnlyDictionary<string, string> values(params (string Key, string Value)[] pairs)
        => pairs.ToDictionary(x => x.Key, x => x.Value);

    // The rest of the hotel: what puts each event on the room's, the guest's and the booking's tags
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

    private static EventModelSliceBuilder bookRoom(EventModelBuilder m)
        => m.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides("BookRoomDecision").ByTag<RoomNumber>(nameof(BookRoom.RoomNumber)).ByTag<GuestEmail>(nameof(BookRoom.Email))
            .Emits<RoomBooked>().TaggedBy<BookingId>().TaggedBy<RoomNumber>();

    // Howard's examples arrange the room's addition, the guest's registration, other bookings and their checkouts
    private static EventModelDescriptor withExamples() => declared(m =>
    {
        hotel(m);
        bookRoom(m)
            .LinksToSpecification("BookRoom/Books a room", new SpecificationBody
            {
                GivenEvents = [new GivenEventDescriptor(nameof(RoomAdded)), new GivenEventDescriptor(nameof(Registered))],
                Act = SpecificationActDescriptor.MessageReceived(nameof(BookRoom), values(("RoomNumber", "101"))),
                Outcomes = [SpecificationOutcomeDescriptor.EventEmitted(nameof(RoomBooked), values())]
            })
            .LinksToSpecification("BookRoom/Allows a booking over one already checked out", new SpecificationBody
            {
                GivenEvents =
                [
                    new GivenEventDescriptor(nameof(RoomAdded)), new GivenEventDescriptor(nameof(Registered)),
                    new GivenEventDescriptor(nameof(RoomBooked)), new GivenEventDescriptor(nameof(CheckedOut))
                ],
                Act = SpecificationActDescriptor.MessageReceived(nameof(BookRoom), values(("RoomNumber", "101"))),
                Outcomes = [SpecificationOutcomeDescriptor.EventEmitted(nameof(RoomBooked), values())]
            });
    });

    // ---------------------------------------------------------------- A6: the boundary

    [Fact]
    public void each_tag_is_narrowed_to_what_the_slice_appends_and_its_examples_arrange()
    {
        var result = plan(withExamples());
        var code = fileOf(result, "BookRoom");

        code.ShouldContain("""
                   return EventTagQuery
                       .For(command.RoomNumber).AndEventsOfType<RoomBooked, RoomAdded, CheckedOut>()
                       .Or(command.Email).AndEventsOfType<Registered, CheckedOut>();
           """.ReplaceLineEndings("\n"));

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void one_todo_names_the_events_carrying_each_tag_that_were_left_out()
    {
        var code = fileOf(plan(withExamples()), "BookRoom");

        code.Split("TODO").Length.ShouldBe(2 + 1); // the Load's one, and the Handle's NotImplementedException
        var todo = string.Join(" ", code.Split('\n').Where(x => x.TrimStart().StartsWith("//")).Select(x => x.Trim()[2..].Trim()));
        // GH-6728 (jasperfx#1445): the model can declare them now, and the TODO says how
        todo.ShouldContain("The model does not say (declare them with .Decides<T>().ByTag<TTag>(...).Of<E1, E2>())");
        todo.ShouldContain("by RoomNumber: RoomReadied, AvailabilityRolled");
        todo.ShouldNotContain("by GuestEmail");
    }

    [Fact]
    public void the_decider_folds_only_the_events_its_boundary_reads()
    {
        var decider = fileOf(plan(withExamples()), "BookRoomDecision");

        foreach (var read in new[] { nameof(RoomBooked), nameof(RoomAdded), nameof(CheckedOut), nameof(Registered) })
        {
            decider.ShouldContain($"public void Apply({read} e)");
        }

        // Before GH-6714 it folded every event carrying the room's tag too
        decider.ShouldNotContain("Apply(RoomReadied e)");
        decider.ShouldNotContain("Apply(AvailabilityRolled e)");
    }

    [Fact]
    public void with_no_examples_a_tag_is_narrowed_to_what_the_slice_appends()
    {
        var result = plan(declared(m =>
        {
            hotel(m);
            bookRoom(m);
        }));
        var code = fileOf(result, "BookRoom");

        code.ShouldContain(".For(command.RoomNumber).AndEventsOfType<RoomBooked>()");

        // RoomBooked does not carry the guest's tag, so nothing the slice declares narrows it: it reads every event that
        // does, and the TODO says so
        code.ShouldContain(".Or(command.Email);");
        var todo = string.Join(" ", code.Split('\n').Where(x => x.TrimStart().StartsWith("//")).Select(x => x.Trim()[2..].Trim()));
        todo.ShouldContain("by RoomNumber: RoomAdded, RoomReadied, AvailabilityRolled, CheckedOut");
        todo.ShouldContain("by GuestEmail, which reads every event carrying it until it is narrowed: Registered, CheckedOut");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void the_events_an_existing_decider_applies_are_read_too()
    {
        var result = plan(declared(m =>
        {
            hotel(m);
            m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<RollRoomDecision>().ByTag<RoomNumber>(nameof(RollRoom.RoomNumber))
                .Emits<AvailabilityRolled>().TaggedBy<RoomNumber>();
        }));

        // RollRoomDecision applies RoomAdded already: the developer said the decision reads it
        fileOf(result, "RollRoom").ShouldContain("return EventTagQuery.For(command.RoomNumber).AndEventsOfType<AvailabilityRolled, RoomAdded>();");
    }

    [Fact]
    public void a_tag_with_nothing_left_out_gets_no_todo()
    {
        var code = fileOf(plan(declared(m => m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides<RollRoomDecision>().ByTag<RoomNumber>(nameof(RollRoom.RoomNumber))
            .Emits<AvailabilityRolled>().TaggedBy<RoomNumber>())), "RollRoom");

        code.ShouldContain("return EventTagQuery.For(command.RoomNumber).AndEventsOfType<AvailabilityRolled, RoomAdded>();");
        code.ShouldNotContain("TODO: the events this boundary reads");
    }

    // ---------------------------------------------------------------- A7: [BoundaryAggregate]

    // GH-6748: since JasperFx 3.36 the source generator infers a [DcbModel] model as a boundary model, with no
    // [BoundaryAggregate], from a use in the model's own assembly. The scaffold writes the decider beside its handler
    [Fact]
    public void a_decider_the_scaffold_writes_needs_no_boundary_aggregate_attribute()
    {
        var result = plan(withExamples());
        var decider = fileOf(result, "BookRoomDecision");

        decider.ShouldContain("public class BookRoomDecision");
        decider.ShouldNotContain("[BoundaryAggregate]");
        decider.ShouldNotContain("using JasperFx.Events.Aggregation;");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void an_existing_decider_in_the_applications_assembly_given_apply_methods_is_not_marked()
    {
        var result = plan(declared(m => m.Command<BookStub>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<StubDecision>().ByTag<RoomNumber>(nameof(BookStub.RoomNumber)).Emits<RoomBooked>().TaggedBy<RoomNumber>()),
            options =>
            {
                options.FindSourceFile = type => type == typeof(StubDecision) ? "Features/StubDecision.cs" : null;
                options.ApplicationAssembly = typeof(StubDecision).Assembly;
            });

        var insert = result.Files.Single(x => x.InsertInto == nameof(StubDecision));
        insert.Attributes.ShouldBeEmpty();
        insert.Code.ShouldContain("public void Apply(RoomBooked e)");

        result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.ApplyMethodsAdded).Message.ShouldNotContain("BoundaryAggregate");
    }

    [Fact]
    public void an_existing_decider_in_another_assembly_given_apply_methods_is_marked_a_boundary_aggregate()
    {
        // The handler goes in an application assembly the decider is not declared in, so the source generator never
        // sees the [DcbModel] use from the decider's own assembly
        var result = plan(declared(m => m.Command<BookStub>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<StubDecision>().ByTag<RoomNumber>(nameof(BookStub.RoomNumber)).Emits<RoomBooked>().TaggedBy<RoomNumber>()),
            options =>
            {
                options.FindSourceFile = type => type == typeof(StubDecision) ? "Features/StubDecision.cs" : null;
                options.ApplicationAssembly = typeof(Wolverine.WolverineOptions).Assembly;
            });

        var insert = result.Files.Single(x => x.InsertInto == nameof(StubDecision));
        insert.Attributes.ShouldBe(["BoundaryAggregate"]);
        insert.Usings.ShouldContain("JasperFx.Events.Aggregation");
        insert.Code.ShouldContain("public void Apply(RoomBooked e)");

        result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.ApplyMethodsAdded).Message
            .ShouldContain("and marked it [BoundaryAggregate]: it is declared in another assembly than the handler");
    }

    [Fact]
    public void a_decider_marked_already_is_not_marked_again()
    {
        var result = plan(declared(m => m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<RollRoomDecision>().ByTag<RoomNumber>(nameof(RollRoom.RoomNumber)).Emits<RoomBooked>().TaggedBy<RoomNumber>()),
            options =>
            {
                options.FindSourceFile = type => type == typeof(RollRoomDecision) ? "Features/RollRoomDecision.cs" : null;
                options.ApplicationAssembly = typeof(Wolverine.WolverineOptions).Assembly;
            });

        result.Files.Single(x => x.InsertInto == nameof(RollRoomDecision)).Attributes.ShouldBeEmpty();
    }

    [Fact]
    public void the_attribute_goes_above_the_declaration_once_and_a_comment_naming_it_is_no_attribute()
    {
        // The stub as the modeling conversation writes it, which says why it is not marked yet
        const string stub = """
            namespace Hotel.Bookings;

            // The decision's state, folded from the events its boundary reads. [BoundaryAggregate] goes on once it has
            // Apply methods: an empty one is error JFXEVT007
            public partial class StubDecision
            {
            }
            """;

        var file = new ScaffoldFile("Features/StubDecision.cs", "public void Apply(RoomBooked e) => throw new NotImplementedException();\n")
        {
            InsertInto = nameof(StubDecision),
            Usings = ["JasperFx.Events.Aggregation"],
            Attributes = ["BoundaryAggregate"]
        };

        var updated = SliceScaffolder.InsertInto(stub, file)!.ReplaceLineEndings("\n");
        updated.ShouldContain("""
            // Apply methods: an empty one is error JFXEVT007
            [BoundaryAggregate]
            public partial class StubDecision
            {
                public void Apply(RoomBooked e) => throw new NotImplementedException();
            }
            """.ReplaceLineEndings("\n"));
        updated.ShouldContain("using JasperFx.Events.Aggregation;");

        // Run again: the attribute is there, on its own line or before the declaration on the same one
        SliceScaffolder.InsertInto(updated, file)!.Split("[BoundaryAggregate]").Length.ShouldBe(3);
        SliceScaffolder.InsertInto("namespace X;\n[BoundaryAggregate] public partial class StubDecision\n{\n}\n", file)!
            .Split("BoundaryAggregate]").Length.ShouldBe(2);
    }

    [Fact]
    public void no_notice_advises_registering_a_decider_as_a_live_aggregation()
    {
        var notices = plan(withExamples()).Notices.Where(x => x.Code == ScaffoldNoticeCodes.RegisterDcbTags).Select(x => x.Message).ToList();

        notices.ShouldNotBeEmpty();
        notices.ShouldAllBe(x => !x.Contains("register BookRoomDecision as a live single-stream aggregation"));

        // GH-6748: nor marked [BoundaryAggregate]: the source generator infers it from its [DcbModel] use
        notices.Single(x => x.Contains("BookRoomDecision"))
            .ShouldContain("BookRoomDecision is a DCB boundary model, folded by the evolver the source generator writes for its [DcbModel] use");

        // With every tag registered, nothing is left to say about the decider
        plan(withExamples(), options => options.RegisteredTagTypes = [typeof(RoomNumber), typeof(GuestEmail)]).Notices
            .Where(x => x.Code == ScaffoldNoticeCodes.RegisterDcbTags)
            .ShouldAllBe(x => !x.Message.Contains("BookRoomDecision"));
    }

    // ---------------------------------------------------------------- A13: SingleTagProjection for a view keyed by one tag

    [Fact]
    public void a_view_of_boundary_events_that_all_carry_one_tag_is_advised_a_single_tag_projection()
    {
        var model = declared(m =>
        {
            hotel(m);
            bookRoom(m);
            m.View<RoomCalendar>().From<RoomBooked>().From<CheckedOut>().From<AvailabilityRolled>();
        });

        // Without a store's multi-stream base, in the notice
        var notice = plan(model).Notices.Single(x => x.Code == ScaffoldNoticeCodes.WriteMultiStreamProjection).Message;
        // GH-6720: as the base of the projection, which keeps the Apply methods that fold the view
        notice.ShouldContain("Or, keyed by the RoomNumber tag every event it folds carries, derive RoomCalendarProjection from the store's " +
                             "Marten.Events.Projections.SingleTagProjection<RoomCalendar, RoomNumber> in place of the identity rules.");

        // With one, beside IdentityFromTag in the projection the scaffold writes
        var projection = plan(model, options =>
        {
            options.MultiStreamProjectionBase = "Marten.Events.Projections.MultiStreamProjection";
            options.EventStore = "polecat";
        }).Files.Single(x => x.RelativePath.EndsWith("RoomCalendarProjection.cs")).Code;
        projection.ShouldContain("//     IdentityFromTag<TTag>();");
        projection.ShouldContain("//     Polecat.Projections.SingleTagProjection<RoomCalendar, RoomNumber>");
    }

    [Fact]
    public void a_view_whose_events_share_no_one_tag_is_not_advised_a_single_tag_projection()
    {
        var notice = plan(declared(m =>
        {
            hotel(m);
            m.View<RoomCalendar>().From<RoomAdded>().From<Registered>();
        })).Notices.Single(x => x.Code == ScaffoldNoticeCodes.WriteMultiStreamProjection).Message;

        notice.ShouldNotContain("SingleTagProjection");
    }
}

public record RoomNumber(int Value);

public record GuestEmail(string Value);

public record BookingId(Guid Value);

public record BookRoom(RoomNumber RoomNumber, GuestEmail Email);

public record RoomAdded(RoomNumber RoomNumber);

public record Registered(GuestEmail Email);

public record RoomBooked(BookingId BookingId, RoomNumber RoomNumber, GuestEmail Email);

public record CheckedOut(BookingId BookingId, RoomNumber RoomNumber, GuestEmail Email);

public record RoomReadied(RoomNumber RoomNumber);

public record AvailabilityRolled(RoomNumber RoomNumber);

public record RollRoom(RoomNumber RoomNumber);

[BoundaryAggregate]
public class RollRoomDecision
{
    public void Apply(AvailabilityRolled e)
    {
    }

    public void Apply(RoomAdded e)
    {
    }
}

public record BookStub(RoomNumber RoomNumber);

// A stub declared ahead of the scaffold: no Apply methods, so no [BoundaryAggregate] yet
public partial class StubDecision;

public class RoomCalendar
{
    public Guid Id { get; set; }
}
