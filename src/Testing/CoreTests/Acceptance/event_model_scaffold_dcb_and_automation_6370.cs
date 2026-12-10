using CoreTests.Acceptance.EventModel4832;
using JasperFx.Descriptors;
using JasperFx.Events.Aggregation;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6370;

// GH-6370: the DCB and automation skeletons the HotelManagement sample (CritterStackSamples) found wanting. The
// automation's [Entity] todo list had no id to load by, so Wolverine refused the handler; and a DCB slice's Load stayed
// a TODO even when .Decides<T>().ByTag<TTag>(member) named the member the tag comes from
public class event_model_scaffold_dcb_and_automation_6370
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Hotel").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_dcb_and_automation_6370).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_dcb_and_automation_6370).Namespace &&
                                 x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions
        {
            RootNamespace = "Hotel",
            ResolveType = resolve,
            // The handlers: this project does not reference Wolverine.Http
            WolverineHttp = false
        });

    private static string handlerOf(ScaffoldPlan plan, string slice)
        => plan.Files.Single(x => x.RelativePath == Path.Combine("Features", slice + ".cs")).Code.ReplaceLineEndings("\n");

    [Fact]
    public void a_declared_tag_member_wrapped_by_its_tag_type_fills_in_Load()
    {
        var result = plan(declared(m => m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides<RollRoomDecision>().ByTag<RoomNumber>(nameof(RollRoom.Number))
            .Emits<RoomRolled>()));

        var code = handlerOf(result, "RollRoom");
        code.ShouldContain("""
                               public static EventTagQuery Load(RollRoom command)
                               {
                                   // The tags this decision reads; narrow it to the events it needs with .AndEventsOfType<...>()
                                   return EventTagQuery.For(new RoomNumber(command.Number));
                               }
                           """.ReplaceLineEndings("\n"));
        code.ShouldNotContain("TODO: the tags");
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.DcbWithoutTagMembers);

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void a_tag_bound_by_convention_reads_the_member_named_like_the_tag()
    {
        // ByTag<BookingWeek>() with no member: the command member named like the tag supplies its value
        var result = plan(declared(m => m.Command<ExtendWindow>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides<WindowDecision>().ByTag<BookingWeek>()
            .Emits<WindowExtended>()));

        handlerOf(result, "ExtendWindow").ShouldContain("return EventTagQuery.For(command.BookingWeek);");
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.DcbWithoutTagMembers);

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void a_stub_command_carries_the_declared_tag_member_typed_as_the_tag()
    {
        var result = plan(declared(m => m.Command("ReadyRoom").TriggeredBy(TriggerKind.MessageHandler)
            .Decides<RollRoomDecision>().ByTag<RoomNumber>("RoomNumber")
            .Emits<RoomRolled>()));

        var code = handlerOf(result, "ReadyRoom");
        code.ShouldContain("public record ReadyRoom(RoomNumber RoomNumber);");
        code.ShouldContain("return EventTagQuery.For(command.RoomNumber);");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void a_boundary_aggregate_is_not_advised_to_be_registered_as_a_live_aggregation()
    {
        var result = plan(declared(m => m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides<RollRoomDecision>().ByTag<RoomNumber>(nameof(RollRoom.Number))
            .Emits<RoomRolled>()));

        var register = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterDcbTags).Message;
        register.ShouldNotContain("live single-stream aggregation");
        register.ShouldContain("RollRoomDecision is a [BoundaryAggregate]");
        register.ShouldContain("opts.Events.RegisterTagType<RoomNumber>();");
    }

    [Fact]
    public void an_automation_whose_trigger_does_not_identify_its_todo_list_queries_it_instead_of_loading_it()
    {
        // The HotelManagement Availability Maintainer: nothing on RoomRolled identifies the window to load
        var result = plan(declared(m =>
        {
            m.View<BookingWindowView>().From<WindowExtended>();
            m.Automation("Availability Maintainer").On<RoomRolled>().On<WindowExtended>()
                .Reads<BookingWindowView>().Publishes<RollRoom>();
        }));

        var code = handlerOf(result, "AvailabilityMaintainer");
        // Not a parameter: Wolverine would refuse the handler with InvalidEntityLoadUsageException
        code.ShouldNotContain("[Entity] BookingWindowView bookingWindowView)");
        code.ShouldContain("public static OutgoingMessages Handle(RoomRolled roomRolled)");
        code.ShouldContain("public static OutgoingMessages Handle(WindowExtended windowExtended)");
        code.ShouldContain("// TODO: nothing on RoomRolled identifies the BookingWindowView to read");

        result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.ReadWithoutIdentity).Subject.ShouldBe("Availability Maintainer");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void an_automation_whose_trigger_carries_the_read_models_id_still_loads_it()
    {
        var result = plan(declared(m => m.Automation("Reschedule").On<GuestMoved>()
            .Reads<BookingWindowView>().Publishes<RollRoom>()));

        handlerOf(result, "Reschedule")
            .ShouldContain("public static OutgoingMessages Handle(GuestMoved guestMoved, [Entity] BookingWindowView bookingWindowView)");
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ReadWithoutIdentity);
    }

    [Fact]
    public void a_stub_command_carries_the_id_of_the_read_model_it_reads()
    {
        var result = plan(declared(m => m.Command("RecordStay").TriggeredBy(TriggerKind.MessageHandler)
            .Reads<BookingWindowView>().Produces<StayRecord>()));

        var code = handlerOf(result, "RecordStay");
        code.ShouldContain("public record RecordStay(Guid BookingWindowViewId);");
        code.ShouldContain("[Entity] BookingWindowView bookingWindowView");
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ReadWithoutIdentity);

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void a_view_of_events_appended_through_a_dcb_boundary_is_not_a_single_stream_snapshot()
    {
        var result = plan(declared(m =>
        {
            m.Command<ExtendWindow>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<WindowDecision>().ByTag<BookingWeek>().Emits<WindowExtended>();
            m.View<BookingWindowView>().From<WindowExtended>();
        }));

        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
        result.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.WriteMultiStreamProjection && x.Subject == "BookingWindowView (view)");
    }
}

public record RoomNumber(int Value);

public record RollRoom(int Number);

public record RoomRolled(int Number);

[BoundaryAggregate]
public class RollRoomDecision
{
    public void Apply(RoomRolled e)
    {
    }
}

public record BookingWeek(string Value);

public record ExtendWindow(BookingWeek BookingWeek);

public record WindowExtended(string Week);

public class WindowDecision
{
    public void Apply(WindowExtended e)
    {
    }
}

public class BookingWindowView
{
    public Guid Id { get; set; }

    public void Apply(WindowExtended e)
    {
    }
}

public record GuestMoved(Guid BookingWindowViewId);

public record StayRecord(Guid Id);
