using CoreTests.Acceptance.EventModel4832;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6720;

// GH-6720 (item 1), from the Wolverine 7.2 HotelManagement take 2 review: the scaffold wrote throwing Apply stubs on five view
// documents that a separate projection class folds -- an EventProjection, a batch IProjection, a MultiStreamProjection or
// SingleTagProjection with its own Apply or Evolve. The stubs were dead code, and every spec passed with them in place. Now
// a view built by a projection class gets no Apply methods: the class the scaffold writes gets them instead, and a class
// the application already has is only advised to be registered, with whatever it does not fold yet. GH-6716's
// stream-response-casing notice is at the bottom.
public class event_model_view_stubs_6720
{
    private const string StandInBase = "CoreTests.Acceptance.EventModel6720.StandInMultiStreamProjection";

    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Hotel").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_view_stubs_6720).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_view_stubs_6720).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model, Action<SliceScaffoldOptions>? configure = null)
    {
        var options = new SliceScaffoldOptions
        {
            RootNamespace = "Hotel", ResolveType = resolve, WolverineHttp = false, FindSourceFile = type => $"Domain/{type.Name}.cs"
        };
        configure?.Invoke(options);
        return SliceScaffolder.Plan(model, options);
    }

    private static ScaffoldPlan planWithBase(EventModelDescriptor model, Action<SliceScaffoldOptions>? configure = null)
        => plan(model, o =>
        {
            o.MultiStreamProjectionBase = StandInBase;
            configure?.Invoke(o);
        });

    private static string projectionOf(ScaffoldPlan plan, string view)
        => ScaffoldCompilation.Unwrapped(plan.Files.Single(x => x.RelativePath.EndsWith(view + "Projection.cs")).Code);

    // ---------------------------------------------------------------- the projection the scaffold writes folds the view

    [Fact]
    public void a_multi_stream_view_gets_its_apply_methods_on_the_projection_and_none_on_the_view()
    {
        var result = planWithBase(declared(m => m.View<GuestRoster>().From<GuestCheckedIn>().From<GuestCheckedOut>().AsMultiStream()));

        // Before: GuestRoster got Apply(GuestCheckedIn e) => throw ..., beside a projection with only identity rules
        result.Files.ShouldNotContain(x => x.InsertInto == nameof(GuestRoster));
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ApplyMethodsAdded);
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ApplyMethodsByHand);

        var projection = projectionOf(result, nameof(GuestRoster));
        projection.ShouldContain($"public class GuestRosterProjection : {StandInBase}<GuestRoster, Guid>");
        projection.ShouldContain("//     Identity<GuestCheckedIn>(e => e.GuestRosterId);");
        projection.ShouldContain("public void Apply(GuestCheckedIn e, GuestRoster guestRoster)");
        projection.ShouldContain("throw new NotImplementedException(\"TODO: GuestRosterProjection.Apply(GuestCheckedIn)\");");
        projection.ShouldContain("public void Apply(GuestCheckedOut e, GuestRoster guestRoster)");

        // The Apply methods follow the constructor, inside the class
        projection.IndexOf("public void Apply(", StringComparison.Ordinal)
            .ShouldBeGreaterThan(projection.IndexOf("public GuestRosterProjection()", StringComparison.Ordinal));

        result.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.RegisterMultiStreamProjection);
    }

    [Fact]
    public void the_projection_compiles_with_the_view_it_folds()
    {
        var result = planWithBase(declared(m => m.View("SuiteBoard").From<GuestCheckedIn>().From<GuestCheckedOut>().AsMultiStream()));

        // A view declared by name is written with only its Id
        var view = result.Files.Single(x => x.RelativePath.EndsWith("SuiteBoard.cs")).Code;
        view.ShouldContain("public class SuiteBoard");
        view.ShouldNotContain("Apply(");

        projectionOf(result, "SuiteBoard").ShouldContain("public void Apply(GuestCheckedIn e, SuiteBoard suiteBoard)");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void an_immutable_view_is_created_and_applied_by_the_projection()
    {
        var result = planWithBase(declared(m => m.View<RoomLedger>().From<GuestCheckedIn>().From<GuestCheckedOut>().AsMultiStream()));

        result.Files.ShouldNotContain(x => x.InsertInto == nameof(RoomLedger));

        var projection = projectionOf(result, nameof(RoomLedger));
        projection.ShouldContain("public RoomLedger Create(GuestCheckedIn e)");
        projection.ShouldContain("TODO: RoomLedgerProjection.Create(GuestCheckedIn) -- return new RoomLedger(...);");
        projection.ShouldContain("public RoomLedger Apply(GuestCheckedOut e, RoomLedger roomLedger)");
        projection.ShouldContain("TODO: RoomLedgerProjection.Apply(GuestCheckedOut) -- return roomLedger with { ... };");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void what_the_view_applies_itself_the_projection_does_not_fold_again()
    {
        // FrontDesk already applies GuestCheckedIn, as a view the earlier scaffold or its author wrote
        var result = planWithBase(declared(m => m.View<FrontDesk>().From<GuestCheckedIn>().From<GuestCheckedOut>().AsMultiStream()));

        result.Files.ShouldNotContain(x => x.InsertInto == nameof(FrontDesk));

        var projection = projectionOf(result, nameof(FrontDesk));
        projection.ShouldNotContain("Apply(GuestCheckedIn");
        projection.ShouldContain("public void Apply(GuestCheckedOut e, FrontDesk frontDesk)");
    }

    [Fact]
    public void a_view_of_dcb_boundary_events_gets_its_apply_methods_on_the_projection()
    {
        var result = planWithBase(declared(m =>
        {
            m.Command<BookSuite>().TriggeredBy(TriggerKind.MessageHandler)
                .Decides<SuiteDecision>().ByTag<SuiteNumber>(nameof(BookSuite.Suite))
                .Emits<SuiteBooked>().TaggedBy<SuiteNumber>();
            m.View<SuiteCalendar>().From<SuiteBooked>();
        }), o => o.EventStore = "marten");

        result.Files.ShouldNotContain(x => x.InsertInto == nameof(SuiteCalendar));
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);

        var projection = projectionOf(result, nameof(SuiteCalendar));
        projection.ShouldContain("public void Apply(SuiteBooked e, SuiteCalendar suiteCalendar)");

        // GH-6714's SingleTagProjection is offered as the base class, so the Apply methods keep folding the view
        projection.ShouldContain("// or, since every event the view folds carries the SuiteNumber tag, derive this class from the store's");
        projection.ShouldContain("//     Marten.Events.Projections.SingleTagProjection<SuiteCalendar, SuiteNumber>");
        projection.ShouldContain("// in place of the identity rules: it keys each SuiteCalendar by that tag");
        projection.ShouldNotContain("no class of your own");
    }

    [Fact]
    public void with_no_store_known_the_notice_puts_the_apply_methods_on_the_projection_to_write()
    {
        var result = plan(declared(m => m.View<GuestRoster>().From<GuestCheckedIn>().AsMultiStream()));

        result.Files.ShouldNotContain(x => x.RelativePath.EndsWith("Projection.cs"));
        result.Files.ShouldNotContain(x => x.InsertInto == nameof(GuestRoster));

        var write = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.WriteMultiStreamProjection).Message;
        write.ShouldContain("It folds the events, so the view gets no Apply methods: give GuestRosterProjection public void Apply(GuestCheckedIn e, GuestRoster guestRoster).");
    }

    [Fact]
    public void a_single_stream_view_still_folds_itself_through_its_own_apply_methods()
    {
        // A snapshot of the view has no class of its own to fold with, so the Apply methods stay on the view
        var result = planWithBase(declared(m => m.View<GuestRoster>().From<GuestCheckedIn>()));

        result.Files.Single(x => x.InsertInto == nameof(GuestRoster)).Code.ShouldContain("public void Apply(GuestCheckedIn e)");
        result.Files.ShouldNotContain(x => x.RelativePath.EndsWith("Projection.cs"));
        result.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
    }

    // ---------------------------------------------------------------- a projection class the application already has

    [Theory]
    [InlineData(nameof(CleaningSchedule), nameof(CleaningScheduleProjection))]   // an EventProjection
    [InlineData(nameof(HousekeepingLog), nameof(HousekeepingLogProjection))]     // a batch IProjection
    [InlineData(nameof(RoomInventory), nameof(RoomInventoryProjection))]         // a SingleTagProjection with its own Apply
    [InlineData(nameof(SalesReport), nameof(SalesReportProjection))]             // a MultiStreamProjection with Evolve
    public void a_view_its_own_projection_class_folds_gets_no_apply_methods(string view, string projection)
    {
        var result = planWithBase(declared(m => m.View(view).From<GuestCheckedIn>().From<GuestCheckedOut>()));

        result.Files.ShouldBeEmpty();
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterMultiStreamProjection);

        var register = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterExistingProjection);
        register.Kind.ShouldBe(ScaffoldNoticeKind.Edit);
        register.Subject.ShouldBe($"{view} (view)");
        register.Message.ShouldContain($"{projection} builds {view}, so the view gets no Apply methods");
        register.Message.ShouldContain($"opts.Projections.Add(new {projection}(), ProjectionLifecycle.Async)");
        register.Message.ShouldNotContain("folds none of");
    }

    [Fact]
    public void the_notice_names_what_an_existing_projection_does_not_fold_yet()
    {
        var register = planWithBase(declared(m => m.View<RoomInventory>().From<GuestCheckedIn>().From<GuestCheckedOut>().From<SuiteBooked>()))
            .Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterExistingProjection).Message;

        register.ShouldContain("It folds none of SuiteBooked yet: give it public void Apply(SuiteBooked e, RoomInventory roomInventory).");
    }

    [Fact]
    public void a_projection_that_takes_its_dependencies_is_registered_with_them()
    {
        planWithBase(declared(m => m.View<StayRoster>().From<GuestCheckedIn>()))
            .Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterExistingProjection).Message
            .ShouldContain("opts.Projections.Add(new StayRosterProjection(...), ProjectionLifecycle.Async)");
    }

    [Fact]
    public void a_class_named_like_a_projection_that_folds_nothing_is_not_taken_for_one()
    {
        // MarkerProjection is a plain class: neither a projection type nor a fold method of its own
        var result = planWithBase(declared(m => m.View<Marker>().From<GuestCheckedIn>()));

        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterExistingProjection);
        result.Files.Single(x => x.InsertInto == nameof(Marker)).Code.ShouldContain("Apply(GuestCheckedIn");
    }

    [Fact]
    public void a_declared_projection_still_gets_the_declared_projection_advice()
    {
        // GH-6713's Projects<T>() wins over the class named for the view
        var result = planWithBase(declared(m => m.View<CleaningSchedule>().From<GuestCheckedIn>().Projects<HousekeepingLogProjection>()));

        result.Files.ShouldBeEmpty();
        result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterDeclaredProjection).Message
            .ShouldContain("opts.Projections.Add(new HousekeepingLogProjection(), ProjectionLifecycle.Async)");
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.RegisterExistingProjection);
    }

    // ---------------------------------------------------------------- GH-6716: the JSON casing of a streamed GET

    private static EventModelDescriptor streamedQuery() => declared(m =>
    {
        m.View<StayCard>().From<GuestCheckedIn>();
        m.Query("GET /api/stays/{stayCardId}").TriggeredBy(TriggerKind.Http).Reads<StayCard>();
    });

    [Fact]
    public void a_streamed_get_on_marten_points_at_the_casing_docs()
    {
        var result = plan(streamedQuery(), o =>
        {
            o.WolverineHttp = true;
            o.EventStore = "marten";
            o.StoreAspNetCoreReferenced = true;
        });

        result.Files.ShouldContain(x => x.Code.Contains("StreamAggregate<StayCard>"));

        var casing = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.StreamResponseCasing);
        casing.Kind.ShouldBe(ScaffoldNoticeKind.Wrote);
        casing.Message.ShouldBe("GET /api/stays/{stayCardId} writes the StayCard as the event store stores its JSON (PascalCase by default on Marten, " +
                                "where a response Wolverine serializes is camelCase). To make the two match, see " +
                                "https://wolverinefx.net/guide/http/marten.html#json-casing-of-streamed-responses");
        SliceScaffolder.StreamResponseCasingDocs.ShouldEndWith("#json-casing-of-streamed-responses");
    }

    [Theory]
    [InlineData("polecat", "Polecat")]
    [InlineData("fisher", "Fisher")]
    public void a_streamed_get_on_polecat_or_fisher_says_both_are_camel_case_by_default(string store, string name)
    {
        var result = plan(streamedQuery(), o =>
        {
            o.WolverineHttp = true;
            o.EventStore = store;
            o.StoreAspNetCoreReferenced = true;
        });

        result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.StreamResponseCasing).Message
            .ShouldContain($"(camelCase by default on {name}, as a response Wolverine serializes is, until either is configured otherwise)");
    }

    [Fact]
    public void a_get_wolverine_serializes_has_no_casing_notice()
    {
        // No store known: the GET loads the view with [ReadModel] and Wolverine writes it
        var result = plan(streamedQuery(), o => o.WolverineHttp = true);

        result.Files.ShouldNotContain(x => x.Code.Contains("StreamAggregate<"));
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.StreamResponseCasing);
    }
}

#region sample types for GH-6720

public abstract class StandInMultiStreamProjection<TDoc, TId>;

public abstract class StandInEventProjection;

public abstract class StandInSingleTagProjection<TDoc, TTag>;

public interface IProjection
{
    Task ApplyAsync(object operations, IReadOnlyList<IStandInEvent> events, CancellationToken cancellation);
}

public interface IStandInEvent;

public record SuiteNumber(int Value);

public record BookSuite(SuiteNumber Suite);

public record GuestCheckedIn(Guid StayId, string Guest);
public record GuestCheckedOut(Guid StayId);
public record SuiteBooked(Guid BookingId, SuiteNumber Suite);

public class StayCard
{
    public Guid Id { get; set; }
}

public class SuiteDecision;

public class GuestRoster
{
    public Guid Id { get; set; }
}

public class SuiteCalendar
{
    public Guid Id { get; set; }
}

public record RoomLedger(Guid Id, int Nights);

public class FrontDesk
{
    public Guid Id { get; set; }
    public void Apply(GuestCheckedIn e) => Id = e.StayId;
}

public class CleaningSchedule
{
    public Guid Id { get; set; }
}

public class CleaningScheduleProjection : StandInEventProjection
{
    public void Project(GuestCheckedIn e, object operations)
    {
    }

    public void Project(GuestCheckedOut e, object operations)
    {
    }
}

public class HousekeepingLog
{
    public Guid Id { get; set; }
}

public class HousekeepingLogProjection : IProjection
{
    public Task ApplyAsync(object operations, IReadOnlyList<IStandInEvent> events, CancellationToken cancellation) => Task.CompletedTask;
}

public class RoomInventory
{
    public Guid Id { get; set; }
}

public class RoomInventoryProjection : StandInSingleTagProjection<RoomInventory, SuiteNumber>
{
    public void Apply(GuestCheckedIn e, RoomInventory inventory)
    {
    }

    public void Apply(GuestCheckedOut e, RoomInventory inventory)
    {
    }
}

public class SalesReport
{
    public Guid Id { get; set; }
}

public class SalesReportProjection : StandInMultiStreamProjection<SalesReport, Guid>
{
    public SalesReport Evolve(SalesReport? snapshot, Guid id, IStandInEvent e) => snapshot ?? new SalesReport { Id = id };
}

public class StayRoster
{
    public Guid Id { get; set; }
}

public class StayRosterProjection(string hotel) : IProjection
{
    public string Hotel { get; } = hotel;

    public Task ApplyAsync(object operations, IReadOnlyList<IStandInEvent> events, CancellationToken cancellation) => Task.CompletedTask;
}

public class Marker
{
    public Guid Id { get; set; }
}

public class MarkerProjection;

#endregion
