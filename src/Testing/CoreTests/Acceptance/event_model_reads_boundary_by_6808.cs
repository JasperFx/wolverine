using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Attributes;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModel6808;

// GH-6808 (follow-up to GH-6741). HotelManagement's CheckOut carries the booking and the guest's email, and CheckedOut
// carries both as [DcbTag]s, so the derived rung has to assume Load() may read the boundary by either, and a "by booking"
// declaration is reported as a SourceDisagreement. [ReadsBoundaryBy] states which tags Load() reads by.
public class event_model_reads_boundary_by_6808
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    private static EventModelDescriptor derived(HandlerChain chain)
    {
        var chains = new List<HandlerChain> { chain };
        var model = new EventModelDescriptor("hotel", chains.Select(EventModelRoles.ForHandlerChain).ToList())
        {
            Aggregates = chains.SelectMany(EventModelRoles.AggregatesFor).DistinctBy(x => x.Type.FullName).ToList()
        };

        return WolverineEventModelSource.FinishModel(model).WithProvenance(EventModelProvenance.Derived);
    }

    private static EventModelDescriptor mergedByBooking(HandlerChain chain)
    {
        var builder = new EventModelBuilder();
        builder.Command<CheckOut>()
            .Decides<CheckOutDecision>().ByTag<BookingId>(nameof(CheckOut.BookingId))
            .Emits<CheckedOut>().TaggedBy<BookingId>().TaggedBy<GuestEmail>();

        return EventModelDescriptor.Merge("hotel",
            [builder.Build("hotel").WithProvenance(EventModelProvenance.Declared), derived(chain)]);
    }

    private static EventModelSliceDescriptor checkOut(EventModelDescriptor model)
        => model.Slices.Single(x => x.Name == nameof(CheckOut));

    private static IEnumerable<string> disagreements(EventModelSliceDescriptor slice)
        => slice.Hotspots.Where(x => x.Origin == HotspotOrigin.SourceDisagreement).Select(x => x.Text);

    private static readonly string Booking = EventTagDescriptor.NameFor(typeof(BookingId));
    private static readonly string Email = EventTagDescriptor.NameFor(typeof(GuestEmail));

    private static HandlerChain unstated() => chainFor<CheckOutHandler>(x => CheckOutHandler.Handle(null!, null));

    private static HandlerChain byBooking() => chainFor<CheckOutByBookingHandler>(x => CheckOutByBookingHandler.Handle(null!, null));

    private static HandlerChain byEmail() => chainFor<CheckOutByEmailHandler>(x => CheckOutByEmailHandler.Handle(null!, null));

    [Fact]
    public void without_the_attribute_the_boundary_is_read_by_every_tag_a_folded_event_carries()
    {
        checkOut(derived(unstated())).Reads.Select(x => x.Tag).ShouldBe([Booking, Email]);
    }

    [Fact]
    public void without_the_attribute_the_by_booking_declaration_still_disagrees()
    {
        disagreements(checkOut(mergedByBooking(unstated()))).ShouldNotBeEmpty();
    }

    [Fact]
    public void the_attribute_reads_the_boundary_by_exactly_the_tags_it_names()
    {
        var reads = checkOut(derived(byBooking())).Reads;

        reads.Select(x => x.Tag).ShouldBe([Booking]);
        reads.Single().Member.ShouldBe(nameof(CheckOut.BookingId));
    }

    [Fact]
    public void no_disagreement_when_the_attribute_and_the_declaration_agree()
    {
        disagreements(checkOut(mergedByBooking(byBooking()))).ShouldBeEmpty();
    }

    [Fact]
    public void a_disagreement_when_the_attribute_and_the_declaration_do_not_agree()
    {
        disagreements(checkOut(mergedByBooking(byEmail()))).ShouldNotBeEmpty();
    }

    [Fact]
    public void the_attribute_on_the_handler_class_counts_too()
    {
        var chain = chainFor<CheckOutStatedOnClassHandler>(x => CheckOutStatedOnClassHandler.Handle(null!, null));
        checkOut(derived(chain)).Reads.Select(x => x.Tag).ShouldBe([Booking]);
    }

    [Fact]
    public void a_tag_no_folded_event_carries_is_a_hotspot()
    {
        var chain = chainFor<CheckOutByRoomHandler>(x => CheckOutByRoomHandler.Handle(null!, null));
        var slice = checkOut(derived(chain));

        slice.Reads.Select(x => x.Tag).ShouldBe([EventTagDescriptor.NameFor(typeof(RoomNumber))]);
        disagreements(slice).ShouldHaveSingleItem().ShouldContain("[ReadsBoundaryBy]");
    }
}

public readonly record struct BookingId(Guid Value);

public readonly record struct GuestEmail(string Value);

public readonly record struct RoomNumber(int Value);

public record CheckOut(BookingId BookingId, GuestEmail Email);

public record CheckedOut([property: DcbTag] BookingId BookingId, [property: DcbTag] GuestEmail Email);

public class CheckOutDecision
{
    public bool CheckedOut { get; private set; }

    public void Apply(CheckedOut _) => CheckedOut = true;
}

[WolverineIgnore]
public class CheckOutHandler
{
    public static EventTagQuery Load(CheckOut command) => EventTagQuery.For(command.BookingId);

    public static CheckedOut? Handle(CheckOut command, [DcbModel] CheckOutDecision? decision)
        => decision is { CheckedOut: false } ? new CheckedOut(command.BookingId, command.Email) : null;
}

[WolverineIgnore]
#region sample_reads_boundary_by
public class CheckOutByBookingHandler
{
    // Load() builds the query from the booking alone, though CheckOut also carries the guest's email
    [ReadsBoundaryBy(typeof(BookingId))]
    public static EventTagQuery Load(CheckOut command) => EventTagQuery.For(command.BookingId);

    public static CheckedOut? Handle(CheckOut command, [DcbModel] CheckOutDecision? decision)
        => decision is { CheckedOut: false } ? new CheckedOut(command.BookingId, command.Email) : null;
}

#endregion

[WolverineIgnore]
public class CheckOutByEmailHandler
{
    [ReadsBoundaryBy(typeof(GuestEmail))]
    public static EventTagQuery Load(CheckOut command) => EventTagQuery.For(command.Email);

    public static CheckedOut? Handle(CheckOut command, [DcbModel] CheckOutDecision? decision)
        => decision is { CheckedOut: false } ? new CheckedOut(command.BookingId, command.Email) : null;
}

[WolverineIgnore]
[ReadsBoundaryBy(typeof(BookingId))]
public class CheckOutStatedOnClassHandler
{
    public static EventTagQuery Load(CheckOut command) => EventTagQuery.For(command.BookingId);

    public static CheckedOut? Handle(CheckOut command, [DcbModel] CheckOutDecision? decision)
        => decision is { CheckedOut: false } ? new CheckedOut(command.BookingId, command.Email) : null;
}

[WolverineIgnore]
public class CheckOutByRoomHandler
{
    // Wrong: nothing CheckOutDecision folds is tagged by a room
    [ReadsBoundaryBy(typeof(RoomNumber))]
    public static EventTagQuery Load(CheckOut command) => EventTagQuery.For(new RoomNumber(1));

    public static CheckedOut? Handle(CheckOut command, [DcbModel] CheckOutDecision? decision)
        => decision is { CheckedOut: false } ? new CheckedOut(command.BookingId, command.Email) : null;
}
