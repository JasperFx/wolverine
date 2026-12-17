using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.Descriptors;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using Wolverine.Configuration;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModel6372;

// GH-6372: describe-event-model for a DCB application, in the shape of the HotelManagement sample's Book Room.
// The boundary query of a handler taking [DcbModel] IEventBoundary<T> read only the events the handler emits, so
// the guest's tag came out "(no event types)"; and a View whose projection is registered said "handled by: nothing
// yet". Nothing here reads a method body: the boundary is folded from the model's Apply methods and the tags the
// events carry, and a view's projection comes from the store's registration.
public class describe_event_model_dcb_6372
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    private static IEnumerable<HandlerChain> hotel()
    {
        yield return chainFor<AddRoomHandler>(x => AddRoomHandler.Handle(null!));
        yield return chainFor<RegisterGuestHandler>(x => RegisterGuestHandler.Handle(null!));
        yield return chainFor<CheckOutHandler>(x => CheckOutHandler.Handle(null!));
        yield return chainFor<BookRoomHandler>(x => BookRoomHandler.Handle(null!, null!));
        yield return chainFor<BookSuiteHandler>(x => BookSuiteHandler.Handle(null!, null!));
        yield return chainFor<ExtendStayHandler>(x => ExtendStayHandler.Handle(null!, null!));
    }

    // What WolverineEventModelSource.Describe does with a compiled handler graph: one slice per chain, and every
    // aggregate the chains name with the events it applies
    private static EventModelDescriptor model(params EventModelSliceDescriptor[] declared)
    {
        var chains = hotel().ToList();
        var slices = chains.Select(EventModelRoles.ForHandlerChain).Concat(declared).ToList();
        var aggregates = new List<AggregateDescriptor>();
        foreach (var aggregate in chains.SelectMany(EventModelRoles.AggregatesFor))
        {
            if (aggregates.All(x => x.Type.FullName != aggregate.Type.FullName)) aggregates.Add(aggregate);
        }

        return WolverineEventModelSource.FinishModel(new EventModelDescriptor("hotel", slices) { Aggregates = aggregates });
    }

    private static EventModelSliceDescriptor slice(EventModelDescriptor model, string name) => model.Slices.Single(x => x.Name == name);

    [Fact]
    public void an_event_boundary_parameter_decides_against_the_model_it_folds()
    {
        var chain = chainFor<BookRoomHandler>(x => BookRoomHandler.Handle(null!, null!));

        EventModelRoles.ForHandlerChain(chain).AggregateTypes.Select(x => x.Name).ShouldBe([nameof(BookingDecision)]);

        // The model, not IEventBoundary<BookingDecision>, with the events its Apply methods take
        var aggregate = EventModelRoles.AggregatesFor(chain).ShouldHaveSingleItem();
        aggregate.Type.Name.ShouldBe(nameof(BookingDecision));
        aggregate.Kind.ShouldBe(AggregateKind.BoundaryModel);
        aggregate.AppliedEvents.Select(x => x.Name).ShouldBe([nameof(RoomAdded), nameof(GuestRegistered), nameof(RoomBooked), nameof(CheckedOut)]);
    }

    [Fact]
    public void the_boundary_reads_the_model_by_each_tag_the_command_carries()
    {
        slice(model(), nameof(BookRoom)).Reads.Select(x => (x.Kind, x.Type.Name, x.Tag, x.Member)).ShouldBe(
        [
            (BoundaryReadKind.Model, nameof(BookingDecision), "roomNo", nameof(BookRoom.Room)),
            (BoundaryReadKind.Model, nameof(BookingDecision), "guestKey", nameof(BookRoom.Guest))
        ]);
    }

    [Fact]
    public void the_boundary_query_reads_each_tag_through_the_folded_events_that_carry_it()
    {
        var m = model();
        var query = EventModelBoundaryQueries.For(m, slice(m, nameof(BookRoom)));

        query.Terms.Select(x => (x.Tag, string.Join(", ", x.EventTypes.Select(t => t.Name)))).ShouldBe(
        [
            // the slice's own append condition first, then what BookingDecision applies that carries the room
            ("roomNo", "RoomBooked, RoomAdded, CheckedOut"),
            // GuestRegistered and CheckedOut carry the guest; RoomAdded and RoomBooked never do
            ("guestKey", "GuestRegistered, CheckedOut")
        ]);
    }

    [Fact]
    public void the_upstream_query_narrows_each_tag_the_same_way()
    {
        // Since JasperFx 3.24.0 (jasperfx#1382) EventModelDescriptor.BoundaryQueryFor keeps on each tag only the
        // folded events that carry it, the same rule as the narrowing above. Before GH-6372 the model was the
        // IEventBoundary<T> interface, which applies nothing, so the guest's term came out empty
        var m = model();
        var query = m.BoundaryQueryFor(slice(m, nameof(BookRoom)));

        query.Terms.Single(x => x.Tag == "guestKey").EventTypes.Select(x => x.Name)
            .ShouldBe([nameof(GuestRegistered), nameof(CheckedOut)]);

        string render(BoundaryQueryDescriptor q) => string.Join("; ", q.Terms
            .Select(x => $"{x.Tag}: {string.Join(", ", x.EventTypes.Select(t => t.Name).Order())}"));

        render(query).ShouldBe(render(EventModelBoundaryQueries.For(m, slice(m, nameof(BookRoom)))));
    }

    [Fact]
    public void an_event_boundary_and_a_plain_dcb_model_describe_the_same_boundary()
    {
        // BookSuite is BookRoom with [DcbModel] SuiteDecision for [DcbModel] IEventBoundary<BookingDecision>, and
        // SuiteBooked for RoomBooked
        var m = model();
        string render(string name, string booked) => string.Join("; ", EventModelBoundaryQueries.For(m, slice(m, name)).Terms
            .Select(x => $"{x.Tag}: {string.Join(", ", x.EventTypes.Select(t => t.Name == booked ? "Booked" : t.Name))}"));

        render(nameof(BookSuite), nameof(SuiteBooked)).ShouldBe(render(nameof(BookRoom), nameof(RoomBooked)));
        render(nameof(BookSuite), nameof(SuiteBooked)).ShouldBe("roomNo: Booked, RoomAdded, CheckedOut; guestKey: GuestRegistered, CheckedOut");
    }

    [Fact]
    public void an_event_whose_tags_the_model_does_not_know_stays_on_every_term()
    {
        // Nothing in the model emits EarlyArrival, so nobody reports its tags: the model cannot say a term does
        // not read it
        var m = model();
        var query = EventModelBoundaryQueries.For(m, slice(m, nameof(ExtendStay)));

        query.Terms.Select(x => (x.Tag, string.Join(", ", x.EventTypes.Select(t => t.Name)))).ShouldBe(
        [
            ("roomNo", "RoomBooked, EarlyArrival"),
            ("guestKey", "EarlyArrival")
        ]);
    }

    [Fact]
    public void describe_event_model_prints_the_narrowed_boundary_query()
    {
        var text = EventModelReport.Plain(model()).ReplaceLineEndings("\n");

        // GH-6728 (jasperfx#1445): each read names the events BookingDecision folds, which the code reads through it
        const string folds = "folds [RoomAdded, GuestRegistered, RoomBooked, CheckedOut]";
        text.ShouldContain($"boundary reads: BookingDecision (model) {folds} by roomNo from Room; BookingDecision (model) {folds} by guestKey from Guest");
        text.ShouldContain("boundary query: roomNo: RoomBooked, RoomAdded, CheckedOut; guestKey: GuestRegistered, CheckedOut");
        text.ShouldNotContain("(no event types)");
    }

    [Fact]
    public void a_view_with_a_registered_projection_is_handled_by_that_projection()
    {
        var registered = new[]
        {
            // A multi-stream projection: its aggregate is the read model
            projection(SubscriptionType.MultiStreamProjection, "BookingLookupProjection", typeof(BookingLookupProjection), aggregate: typeof(BookingLookup)),
            // A batch IProjection registered under the read model's own name, naming nothing it writes
            projection(SubscriptionType.EventProjection, nameof(RoomAvailability), typeof(RoomAvailabilityProjection)),
            // An event projection that declares the documents it writes
            projection(SubscriptionType.EventProjection, "RosterProjection", typeof(GuestRosterProjection), published: [typeof(GuestRoster)]),
            // A subscription builds nothing
            projection(SubscriptionType.Subscription, nameof(CleaningSchedule), typeof(CleaningScheduleProjection)),
        };

        var described = EventModelProjections.WithRegisteredProjections(
            model(view<BookingLookup>(), view<RoomAvailability>(), view<GuestRoster>(), view<CleaningSchedule>()), registered);

        slice(described, nameof(BookingLookup)).ProjectionTypes.Select(x => x.Name).ShouldBe([nameof(BookingLookupProjection)]);
        slice(described, nameof(RoomAvailability)).ProjectionTypes.Select(x => x.Name).ShouldBe([nameof(RoomAvailabilityProjection)]);
        slice(described, nameof(GuestRoster)).ProjectionTypes.Select(x => x.Name).ShouldBe([nameof(GuestRosterProjection)]);
        slice(described, nameof(CleaningSchedule)).ProjectionTypes.ShouldBeEmpty();

        var text = EventModelReport.Plain(described).ReplaceLineEndings("\n");
        text.ShouldContain("handled by: BookingLookupProjection (projection)");
        text.ShouldContain("handled by: RoomAvailabilityProjection (projection)");
        text.ShouldContain("handled by: GuestRosterProjection (projection)");

        EventModelReport.Slices(described).Single(x => x.Heading.StartsWith(nameof(RoomAvailability))).Implemented.ShouldBeTrue();
        EventModelReport.Slices(described).Single(x => x.Heading.StartsWith(nameof(CleaningSchedule))).Implemented.ShouldBeFalse();
    }

    [Fact]
    public void a_view_that_already_names_its_projection_keeps_it()
    {
        var declared = view<RoomAvailability>() with { ProjectionTypes = [TypeDescriptor.For(typeof(GuestRosterProjection))] };
        var registered = new[] { projection(SubscriptionType.EventProjection, nameof(RoomAvailability), typeof(RoomAvailabilityProjection)) };

        var described = EventModelProjections.WithRegisteredProjections(model(declared), registered);

        slice(described, nameof(RoomAvailability)).ProjectionTypes.Select(x => x.Name).ShouldBe([nameof(GuestRosterProjection)]);
    }

    [Fact]
    public void a_projection_is_not_what_handles_a_command_slice()
    {
        // On a command slice a projection consumes the slice's events; it does not implement the slice
        var command = EventModelSliceDescriptor.Named("DeclaredOnly") with
        {
            Pattern = SlicePattern.Command,
            ProjectionTypes = [TypeDescriptor.For(typeof(BookingLookupProjection))]
        };

        var text = EventModelReport.Plain(new EventModelDescriptor("hotel", [command])).ReplaceLineEndings("\n");
        text.ShouldContain("handled by: nothing yet");
    }

    private static EventModelSliceDescriptor view<T>() => EventModelSliceDescriptor.Named(typeof(T).Name) with
    {
        Pattern = SlicePattern.View,
        ReadModelTypes = [TypeDescriptor.For(typeof(T))]
    };

    private static SubscriptionDescriptor projection(SubscriptionType type, string name, Type implementation,
        Type? aggregate = null, Type[]? published = null) => new(type)
    {
        Name = name,
        ImplementationType = TypeDescriptor.For(implementation),
        AggregateType = aggregate is null ? null : TypeDescriptor.For(aggregate),
        PublishedTypes = (published ?? []).Select(TypeDescriptor.For).ToArray()
    };
}

#region sample types for GH-6372

/// <summary>A room, by its number.</summary>
public record RoomNo(int Value);

/// <summary>A guest, by email.</summary>
public record GuestKey(string Value);

public record AddRoom(RoomNo Room);
public record RegisterGuest(GuestKey Guest);
public record CheckOut(Guid BookingId, RoomNo Room, GuestKey Guest);
public record BookRoom(RoomNo Room, GuestKey Guest);
public record BookSuite(RoomNo Room, GuestKey Guest);
public record ExtendStay(RoomNo Room, GuestKey Guest);

public record RoomAdded([property: DcbTag] RoomNo Room);
public record GuestRegistered([property: DcbTag] GuestKey Guest);
public record RoomBooked(Guid BookingId, [property: DcbTag] RoomNo Room);
public record SuiteBooked(Guid BookingId, [property: DcbTag] RoomNo Room);
public record CheckedOut(Guid BookingId, [property: DcbTag] RoomNo Room, [property: DcbTag] GuestKey Guest);
public record EarlyArrival(Guid BookingId);

public class BookingDecision
{
    public void Apply(RoomAdded e) { }
    public void Apply(GuestRegistered e) { }
    public void Apply(RoomBooked e) { }
    public void Apply(CheckedOut e) { }
}

public class SuiteDecision
{
    public void Apply(RoomAdded e) { }
    public void Apply(GuestRegistered e) { }
    public void Apply(SuiteBooked e) { }
    public void Apply(CheckedOut e) { }
}

public class StayDecision
{
    public void Apply(RoomBooked e) { }
    public void Apply(EarlyArrival e) { }
}

public class AddRoomHandler
{
    [Emits(typeof(RoomAdded))]
    public static void Handle(AddRoom command) { }
}

public class RegisterGuestHandler
{
    [Emits(typeof(GuestRegistered))]
    public static void Handle(RegisterGuest command) { }
}

public class CheckOutHandler
{
    [Emits(typeof(CheckedOut))]
    public static void Handle(CheckOut command) { }
}

// The sample's Book Room: the boundary is taken as IEventBoundary<T>, and the event is appended to it
public class BookRoomHandler
{
    public static EventTagQuery Load(BookRoom command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomAdded, RoomBooked, CheckedOut>()
            .Or(command.Guest).AndEventsOfType<GuestRegistered>();

    [Emits(typeof(RoomBooked))]
    public static void Handle(BookRoom command, [DcbModel] IEventBoundary<BookingDecision> boundary)
    {
    }
}

// The same decision, with the model taken as [DcbModel] T
public class BookSuiteHandler
{
    public static EventTagQuery Load(BookSuite command) => EventTagQuery.For(command.Room).Or(command.Guest);

    public static SuiteBooked Handle(BookSuite command, [DcbModel] SuiteDecision decision) => new(Guid.NewGuid(), command.Room);
}

// Decides against an event (EarlyArrival) that no slice of the model emits
public class ExtendStayHandler
{
    public static EventTagQuery Load(ExtendStay command) => EventTagQuery.For(command.Room).Or(command.Guest);

    public static void Handle(ExtendStay command, [DcbModel] StayDecision decision)
    {
    }
}

public class BookingLookup;
public class RoomAvailability;
public class GuestRoster;
public class CleaningSchedule;
public class BookingLookupProjection;
public class RoomAvailabilityProjection;
public class GuestRosterProjection;
public class CleaningScheduleProjection;

#endregion
