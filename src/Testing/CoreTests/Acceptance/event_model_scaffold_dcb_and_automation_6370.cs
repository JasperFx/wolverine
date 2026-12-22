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

    private static ScaffoldPlan plan(EventModelDescriptor model, Action<SliceScaffoldOptions>? configure = null)
    {
        var options = new SliceScaffoldOptions
        {
            RootNamespace = "Hotel",
            ResolveType = resolve,
            // The handlers: this project does not reference Wolverine.Http
            WolverineHttp = false
        };
        configure?.Invoke(options);
        return SliceScaffolder.Plan(model, options);
    }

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
                                   return EventTagQuery.For(new RoomNumber(command.Number)).AndEventsOfType<RoomRolled>();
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

        // GH-6714: narrowed to the events the slice appends
        handlerOf(result, "ExtendWindow").ShouldContain("return EventTagQuery.For(command.BookingWeek).AndEventsOfType<WindowExtended>();");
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
        code.ShouldContain("return EventTagQuery.For(command.RoomNumber).AndEventsOfType<RoomRolled>();");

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
        register.ShouldContain("RollRoomDecision is a DCB boundary model, folded by the evolver the source generator writes for its [DcbModel] use");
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
        code.ShouldContain("// TODO: read the BookingWindowView: query it in a Load method on this class, or give RoomRolled a BookingWindowViewId for [Entity]");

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

    // GH-6379: the follow-ups to the above from the HotelManagement sample

    private static EventModelDescriptor rooms() => declared(m =>
    {
        m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides<RollRoomDecision>().ByTag<RoomNumber>(nameof(RollRoom.Number))
            .Emits<RoomRolled>().TaggedBy<RoomNumber>();

        // Reads the room by the same tag, so its boundary reads RoomRolled, which only RollRoom appends
        m.Command("ReadyRoom").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("ReadyRoomDecision").ByTag<RoomNumber>("RoomNumber")
            .Emits("RoomReadied").TaggedBy<RoomNumber>();
    });

    [Fact]
    public void a_decider_gets_Apply_methods_for_the_events_its_boundary_reads_as_well_as_the_ones_it_emits()
    {
        // GH-6714: what its boundary reads is what the slice's declarations show it reads -- here an example arranging
        // RoomRolled -- not every event the model tags with the tag it reads by
        var result = plan(declared(m =>
        {
            m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<RollRoomDecision>().ByTag<RoomNumber>(nameof(RollRoom.Number))
                .Emits<RoomRolled>().TaggedBy<RoomNumber>()
                .LinksToSpecification("RollRoom/rolls a readied room", new SpecificationBody
                {
                    GivenEvents = [new GivenEventDescriptor("RoomReadied")],
                    Outcomes = [SpecificationOutcomeDescriptor.EventEmitted(nameof(RoomRolled), new Dictionary<string, string>())]
                });

            m.Command("ReadyRoom").TriggeredBy(TriggerKind.MessageHandler)
                .Decides("ReadyRoomDecision").ByTag<RoomNumber>("RoomNumber")
                .Emits("RoomReadied").TaggedBy<RoomNumber>()
                .LinksToSpecification("ReadyRoom/readies a rolled room", new SpecificationBody
                {
                    GivenEvents = [new GivenEventDescriptor(nameof(RoomRolled))],
                    Outcomes = [SpecificationOutcomeDescriptor.EventEmitted("RoomReadied", new Dictionary<string, string>())]
                });
        }));

        // A decider the scaffold writes folds what its slice emits and what its examples arrange
        var decider = result.Files.Single(x => x.RelativePath == Path.Combine("Features", "ReadyRoomDecision.cs")).Code;
        decider.ShouldContain("public void Apply(RoomReadied e)");
        decider.ShouldContain("public void Apply(RoomRolled e)");

        // An existing decider is told the read event it is missing, not the one it already applies
        var byHand = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.ApplyMethodsByHand &&
                                                x.Subject.Contains(nameof(RollRoomDecision))).Message;
        byHand.ShouldContain("public void Apply(RoomReadied e)");
        byHand.ShouldNotContain("Apply(RoomRolled e)");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void a_decider_gets_no_Apply_methods_for_tagged_events_nothing_it_declares_reads()
    {
        // GH-6714: RoomRolled carries the room's tag, but nothing ReadyRoom declares says it reads it: the Load TODO names it
        var result = plan(rooms());

        var decider = result.Files.Single(x => x.RelativePath == Path.Combine("Features", "ReadyRoomDecision.cs")).Code;
        decider.ShouldContain("public void Apply(RoomReadied e)");
        decider.ShouldNotContain("Apply(RoomRolled e)");

        var load = handlerOf(result, "ReadyRoom");
        load.ShouldContain("return EventTagQuery.For(command.RoomNumber).AndEventsOfType<RoomReadied>();");
        string.Join(" ", load.Split('\n').Where(x => x.TrimStart().StartsWith("//")).Select(x => x.Trim()[2..].Trim()))
            .ShouldContain("Add any of these the decision also needs -- by RoomNumber: RoomRolled");
    }

    [Fact]
    public void a_decider_reading_nothing_by_tag_folds_only_what_it_emits()
    {
        var result = plan(declared(m =>
        {
            m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
                .Emits<RoomRolled>().TaggedBy<RoomNumber>();
            m.Command("ReadyRoom").TriggeredBy(TriggerKind.MessageHandler)
                .DeciderModel("ReadyRoomDecision").Emits("RoomReadied");
        }));

        var decider = result.Files.Single(x => x.RelativePath == Path.Combine("Features", "ReadyRoomDecision.cs")).Code;
        decider.ShouldContain("public void Apply(RoomReadied e)");
        decider.ShouldNotContain("Apply(RoomRolled e)");
    }

    [Fact]
    public void the_decide_methods_decider_parameter_is_nullable()
    {
        // [DcbModel] is not Required: Wolverine passes null until an event matches the query
        handlerOf(plan(rooms()), "RollRoom")
            .ShouldContain("public static RoomRolled Handle(RollRoom command, [DcbModel] RollRoomDecision? rollRoomDecision)");
    }

    [Fact]
    public void an_automation_is_written_to_its_own_slice_file_not_appended_to_its_trigger_events_file()
    {
        // RoomRolled is declared in another chapter's file; the automation belongs to its own chapter
        var result = plan(declared(m => m.Automation("Room Roller").InChapter("Availability").On<RoomRolled>()
                .Publishes<RollRoom>()),
            options => options.FindSourceFile = type => type == typeof(RoomRolled) ? "Features/Rooms/RollRoom.cs" : null);

        result.Files.ShouldNotContain(x => x.AppendClass != null);
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.HandlerAppended);

        var handler = result.Files.Single(x => x.RelativePath == Path.Combine("Features", "Availability", "RoomRoller.cs")).Code;
        handler.ShouldContain("namespace Hotel.Availability;");
        handler.ShouldContain("public static class RoomRollerHandler");
        handler.ShouldContain("public static OutgoingMessages Handle(RoomRolled roomRolled)");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void a_command_handler_is_still_appended_to_the_file_that_declares_its_command()
    {
        var result = plan(declared(m => m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<RollRoomDecision>().ByTag<RoomNumber>(nameof(RollRoom.Number)).Emits<RoomRolled>()),
            options => options.FindSourceFile = type => type == typeof(RollRoom) ? "Features/Rooms/RollRoom.cs" : null);

        result.Files.Single(x => x.AppendClass == "RollRoomHandler").RelativePath.ShouldBe("Features/Rooms/RollRoom.cs");
    }

    [Fact]
    public void without_the_stores_registrations_the_tag_notice_says_to_register_them_if_not_already()
    {
        var register = plan(rooms()).Notices
            .Single(x => x.Code == ScaffoldNoticeCodes.RegisterDcbTags && x.Subject == nameof(RollRoom)).Message;

        register.ShouldContain("with the event store if you haven't already");
        register.ShouldContain("opts.Events.RegisterTagType<RoomNumber>();");
    }

    [Fact]
    public void the_tag_notice_leaves_out_the_tag_types_the_store_registers()
    {
        // GH-6748: WindowDecision is no [BoundaryAggregate], and the handler goes in another assembly than it, so the
        // source generator cannot infer it from the [DcbModel] use: only marking it is left to say
        var result = plan(declared(m => m.Command<ExtendWindow>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<WindowDecision>().ByTag<BookingWeek>().Emits<WindowExtended>()),
            options =>
            {
                options.RegisteredTagTypes = [typeof(BookingWeek)];
                options.ApplicationAssembly = typeof(Wolverine.WolverineOptions).Assembly;
            });

        var register = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterDcbTags).Message;
        register.ShouldNotContain("RegisterTagType");
        register.ShouldNotContain("if you haven't already");
        register.ShouldContain("registers the tag type(s) the decision reads (BookingWeek) already");
        // GH-6714: and that is to be marked [BoundaryAggregate], never registered as a live aggregation
        register.ShouldContain("WindowDecision is declared in another assembly than the handler");
        register.ShouldContain("so it is marked [BoundaryAggregate]");
        register.ShouldNotContain("register WindowDecision as a live single-stream aggregation");
    }

    [Fact]
    public void a_boundary_aggregate_reading_only_registered_tags_needs_no_tag_notice()
    {
        var result = plan(declared(m => m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<RollRoomDecision>().ByTag<RoomNumber>(nameof(RollRoom.Number)).Emits<RoomRolled>()),
            options => options.RegisteredTagTypes = [typeof(RoomNumber)]);

        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterDcbTags);
    }

    [Fact]
    public void the_tag_notice_lists_only_the_unregistered_tag_types_when_the_store_registers_others()
    {
        var result = plan(declared(m => m.Command<RollRoom>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<RollRoomDecision>().ByTag<RoomNumber>(nameof(RollRoom.Number)).Emits<RoomRolled>()),
            options => options.RegisteredTagTypes = [typeof(BookingWeek)]);

        var register = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterDcbTags).Message;
        register.ShouldContain("opts.Events.RegisterTagType<RoomNumber>();");
        register.ShouldNotContain("if you haven't already");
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
