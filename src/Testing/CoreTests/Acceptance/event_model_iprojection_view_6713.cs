using JasperFx.Descriptors;
using JasperFx.Events.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6713;

// GH-6713, found in the Wolverine 7.2 HotelManagement rehearsal: a batch IProjection registered as
// opts.Projections.Add(new CleaningScheduleProjection(), ProjectionLifecycle.Async, "CleaningSchedule") was joined to its
// declared view by describe-event-model (GH-6372), but on the declared rung, so the slice stayed declared-only. The scaffold
// went on saying "the model sees no code behind its slice" and advised Snapshot<CleaningSchedule>(), which is wrong for a
// view built from events appended through a DCB boundary.
public class event_model_iprojection_view_6713
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Hotel").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_iprojection_view_6713).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_iprojection_view_6713).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model, Action<SliceScaffoldOptions>? configure = null)
    {
        var options = new SliceScaffoldOptions { RootNamespace = "Hotel", ResolveType = resolve, WolverineHttp = false };
        configure?.Invoke(options);
        return SliceScaffolder.Plan(model, options);
    }

    private static EventModelSliceDescriptor slice(EventModelDescriptor model, string name)
        => model.Slices.Single(x => x.Name == name);

    private static SubscriptionDescriptor projection(string name, Type implementation, Type? aggregate = null,
        Type[]? published = null, SubscriptionType type = SubscriptionType.EventProjection) => new(type)
    {
        Name = name,
        ImplementationType = TypeDescriptor.For(implementation),
        AggregateType = aggregate is null ? null : TypeDescriptor.For(aggregate),
        PublishedTypes = (published ?? []).Select(TypeDescriptor.For).ToArray()
    };

    private static EventModelDescriptor cleaningSchedule(Action<EventModelSliceBuilder>? configure = null) => declared(m =>
    {
        var view = m.View<CleaningSchedule>().From<RoomBooked>().From<CheckedOut>();
        configure?.Invoke(view);
    });

    // ---- the join: a registered projection is code behind the view ----

    [Fact]
    public void a_batch_projection_registered_under_the_views_name_implements_it()
    {
        var model = cleaningSchedule();
        SliceScaffolder.IsDeclaredOnly(slice(model, nameof(CleaningSchedule))).ShouldBeTrue();

        var described = EventModelProjections.WithRegisteredProjections(model,
            [projection(nameof(CleaningSchedule), typeof(CleaningScheduleProjection))]);

        var view = slice(described, nameof(CleaningSchedule));
        view.ProjectionTypes.Select(x => x.Name).ShouldBe([nameof(CleaningScheduleProjection)]);
        view.ProvenanceFor(EventModelRole.ProjectionTypes).ShouldBe(EventModelProvenance.Derived);
        SliceScaffolder.IsDeclaredOnly(view).ShouldBeFalse();
        SliceScaffolder.IsImplemented(view).ShouldBeTrue();

        // What was declared stays declared
        view.ProvenanceFor(EventModelRole.ReadModelTypes).ShouldBe(EventModelProvenance.Declared);
        view.ProvenanceFor(EventModelRole.ConsumedEvents).ShouldBe(EventModelProvenance.Declared);
        view.Provenance.ShouldBe(EventModelProvenance.Derived);
    }

    [Fact]
    public void the_scaffold_has_nothing_to_say_about_a_view_its_batch_projection_implements()
    {
        var described = EventModelProjections.WithRegisteredProjections(cleaningSchedule(),
            [projection(nameof(CleaningSchedule), typeof(CleaningScheduleProjection))]);

        var result = plan(described);

        result.Files.ShouldBeEmpty();
        result.Notices.ShouldNotContain(x => x.Subject.StartsWith(nameof(CleaningSchedule)));
    }

    [Fact]
    public void a_batch_projection_named_after_the_view_implements_it_under_its_default_name()
    {
        // opts.Projections.Add(new CleaningScheduleProjection(), ProjectionLifecycle.Async): registered under its class name
        var described = EventModelProjections.WithRegisteredProjections(cleaningSchedule(),
            [projection(nameof(CleaningScheduleProjection), typeof(CleaningScheduleProjection))]);

        SliceScaffolder.IsImplemented(slice(described, nameof(CleaningSchedule))).ShouldBeTrue();
    }

    [Fact]
    public void a_projection_that_names_another_document_does_not_join_by_its_class_name()
    {
        var described = EventModelProjections.WithRegisteredProjections(cleaningSchedule(),
            [projection(nameof(CleaningScheduleProjection), typeof(CleaningScheduleProjection), published: [typeof(HousekeepingLog)])]);

        var view = slice(described, nameof(CleaningSchedule));
        view.ProjectionTypes.ShouldBeEmpty();
        SliceScaffolder.IsDeclaredOnly(view).ShouldBeTrue();
    }

    [Fact]
    public void a_declared_projection_that_is_registered_under_any_name_implements_the_view()
    {
        var model = cleaningSchedule(v => v.Projects<HousekeepingProjection>());
        SliceScaffolder.IsDeclaredOnly(slice(model, nameof(CleaningSchedule))).ShouldBeTrue();
        EventModelProjections.HasViewsWithoutProjections(model).ShouldBeTrue();

        var described = EventModelProjections.WithRegisteredProjections(model,
            [projection("Housekeeping", typeof(HousekeepingProjection))]);

        var view = slice(described, nameof(CleaningSchedule));
        view.ProjectionTypes.Select(x => x.Name).ShouldBe([nameof(HousekeepingProjection)]);
        view.ProvenanceFor(EventModelRole.ProjectionTypes).ShouldBe(EventModelProvenance.Derived);
        SliceScaffolder.IsImplemented(view).ShouldBeTrue();

        // Joined once, nothing more to ask the stores
        EventModelProjections.HasViewsWithoutProjections(described).ShouldBeFalse();
    }

    [Fact]
    public void a_declared_projection_that_is_not_registered_leaves_the_view_declared_only()
    {
        var model = cleaningSchedule(v => v.Projects<HousekeepingProjection>());

        var described = EventModelProjections.WithRegisteredProjections(model,
            [projection(nameof(CleaningSchedule), typeof(CleaningScheduleProjection))]);

        var view = slice(described, nameof(CleaningSchedule));
        view.ProjectionTypes.Select(x => x.Name).ShouldBe([nameof(HousekeepingProjection)]);
        SliceScaffolder.IsDeclaredOnly(view).ShouldBeTrue();
    }

    [Fact]
    public void the_projections_naming_no_document_are_the_bare_ones()
    {
        var registered = new[]
        {
            projection(nameof(CleaningSchedule), typeof(CleaningScheduleProjection)),
            projection("Housekeeping", typeof(HousekeepingProjection), published: [typeof(HousekeepingLog)]),
            projection("Lookup", typeof(GuestLookupProjection), aggregate: typeof(GuestLookup), type: SubscriptionType.MultiStreamProjection),
            projection("Mailer", typeof(MailerSubscription), type: SubscriptionType.Subscription)
        };

        EventModelProjections.NamingNoDocument(registered).Select(x => x.Name).ShouldBe([nameof(CleaningScheduleProjection)]);
    }

    // ---- the scaffold's advice for a view that stays declared-only ----

    [Fact]
    public void a_view_that_declares_its_projection_is_advised_to_register_that_projection_not_a_snapshot()
    {
        var result = plan(cleaningSchedule(v => v.Projects<HousekeepingProjection>()));

        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
        var register = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterDeclaredProjection);
        register.Subject.ShouldBe("CleaningSchedule (view)");
        register.Message.ShouldContain("opts.Projections.Add(new HousekeepingProjection(), ProjectionLifecycle.Async)");
        register.Message.ShouldNotContain("Snapshot<");

        // The projection folds the events, so the view is given no Apply methods
        result.Files.ShouldNotContain(x => x.InsertInto == nameof(CleaningSchedule));
    }

    [Fact]
    public void a_view_read_by_an_automation_is_advised_an_inline_registration_of_its_declared_projection()
    {
        var model = declared(m =>
        {
            m.View<CleaningSchedule>().From<RoomBooked>().Projects<HousekeepingProjection>();
            m.Automation("Dispatch").On<RoomBooked>().Reads<CleaningSchedule>().Command<DispatchCleaner>();
        });

        plan(model).Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterDeclaredProjection)
            .Message.ShouldContain("ProjectionLifecycle.Inline");
    }

    [Fact]
    public void a_view_joined_to_no_projection_names_the_bare_projections_the_store_registers()
    {
        var result = plan(cleaningSchedule(), o => o.ProjectionsNamingNoDocument = [TypeDescriptor.For(typeof(HousekeepingProjection))]);

        var declare = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.DeclareViewProjection);
        declare.Subject.ShouldBe("CleaningSchedule (view)");
        declare.Message.ShouldContain("model.View<CleaningSchedule>().Projects<HousekeepingProjection>()");
        declare.Message.ShouldContain("DeleteViewTypeOnTeardown<CleaningSchedule>()");
    }

    [Fact]
    public void no_bare_projection_no_declare_advice()
    {
        plan(cleaningSchedule()).Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.DeclareViewProjection);
    }

    [Fact]
    public void a_view_of_events_an_implemented_dcb_slice_appends_is_not_a_single_stream_snapshot()
    {
        var model = declared(m =>
        {
            m.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<BookingDecision>().ByTag<RoomNumber>(nameof(BookRoom.Room))
                .Emits<RoomBooked>().TaggedBy<RoomNumber>();
            m.View<CleaningSchedule>().From<RoomBooked>();
        });

        // Once BookRoom's handler is written, the code derives the boundary model as the slice's aggregate
        var implemented = model with
        {
            Slices = model.Slices.Select(x => x.Name == nameof(BookRoom)
                ? x with
                {
                    AggregateTypes = [TypeDescriptor.For(typeof(BookingDecision))],
                    HandlerType = TypeDescriptor.For(typeof(BookRoomHandler)),
                    ClaimedBy = new Dictionary<EventModelRole, EventModelProvenance>
                    {
                        [EventModelRole.AggregateTypes] = EventModelProvenance.Derived,
                        [EventModelRole.HandlerType] = EventModelProvenance.Derived
                    }
                }
                : x).ToList()
        };
        SliceScaffolder.IsImplemented(slice(implemented, nameof(BookRoom))).ShouldBeTrue();

        var result = plan(implemented);

        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
        result.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.WriteMultiStreamProjection && x.Subject == "CleaningSchedule (view)");
    }

    [Fact]
    public void a_view_of_events_appended_to_an_aggregate_stream_is_still_a_snapshot()
    {
        var model = declared(m =>
        {
            m.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler).Against<Room>().Emits<RoomBooked>();
            m.View<CleaningSchedule>().From<RoomBooked>();
        });

        plan(model).Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection && x.Message.Contains("Snapshot<CleaningSchedule>"));
    }
}

#region sample types for GH-6713

public record RoomNumber(int Value);

public record BookRoom(RoomNumber Room);
public record DispatchCleaner(Guid JobId);

public record RoomBooked(Guid BookingId, RoomNumber Room);
public record CheckedOut(Guid BookingId);

public class Room
{
    public Guid Id { get; set; }
}

public class BookingDecision
{
    public bool Booked { get; set; }
}

public static class BookRoomHandler;

public class CleaningSchedule
{
    public Guid Id { get; set; }
    public string CleaningStatus { get; set; } = string.Empty;
}

public class HousekeepingLog
{
    public Guid Id { get; set; }
}

public class GuestLookup
{
    public Guid Id { get; set; }
}

// Stand-ins for the projection classes: the join reads only their names, never their bodies
public class CleaningScheduleProjection;
public class HousekeepingProjection;
public class GuestLookupProjection;
public class MailerSubscription;

#endregion
