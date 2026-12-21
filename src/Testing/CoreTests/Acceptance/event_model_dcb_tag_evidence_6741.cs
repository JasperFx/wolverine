using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModel6741;

// GH-6741 (HotelManagement take 2). The derived rung read a DCB boundary's tags from every tag-typed member of the
// command, and an event's tags from every tag-typed member too, so RecordFolioSent(BookingId, GuestEmail, ...) read as
// deciding by booking AND email, and FolioSent([DcbTag] BookingId, GuestEmail, ...) as tagged by both, where the store
// tags FolioSent with its [DcbTag] member alone and Load() queries the booking. Three false SourceDisagreements.
public class event_model_dcb_tag_evidence_6741
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    private static IEnumerable<HandlerChain> hotel()
    {
        yield return chainFor<RecordFolioSentHandler>(x => RecordFolioSentHandler.Handle(null!, null));
        yield return chainFor<CheckOutHandler>(x => CheckOutHandler.Handle(null!, null));
    }

    private static EventModelDescriptor derived()
    {
        var chains = hotel().ToList();
        var model = new EventModelDescriptor("hotel", chains.Select(EventModelRoles.ForHandlerChain).ToList())
        {
            Aggregates = chains.SelectMany(EventModelRoles.AggregatesFor).DistinctBy(x => x.Type.FullName).ToList()
        };

        return WolverineEventModelSource.FinishModel(model).WithProvenance(EventModelProvenance.Derived);
    }

    private static EventModelDescriptor merged(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return EventModelDescriptor.Merge("hotel",
            [builder.Build("hotel").WithProvenance(EventModelProvenance.Declared), derived()]);
    }

    private static EventModelSliceDescriptor slice(EventModelDescriptor model, string name) => model.Slices.Single(x => x.Name == name);

    private static IEnumerable<string> disagreements(EventModelSliceDescriptor slice)
        => slice.Hotspots.Where(x => x.Origin == HotspotOrigin.SourceDisagreement).Select(x => x.Text);

    private static readonly string Booking = EventTagDescriptor.NameFor(typeof(BookingId));
    private static readonly string Email = EventTagDescriptor.NameFor(typeof(GuestEmail));

    [Fact]
    public void an_event_with_a_dcb_tag_member_is_tagged_by_it_alone()
    {
        var tags = slice(derived(), nameof(RecordFolioSent)).EventTags.Single(x => x.Event.Name == nameof(FolioSent));
        tags.Tags.ShouldBe([Booking]);
    }

    [Fact]
    public void a_command_member_no_folded_event_carries_is_not_read_as_a_boundary_tag()
    {
        // FolioSentDecision folds FolioSettled and FolioSent, which carry the booking alone
        slice(derived(), nameof(RecordFolioSent)).Reads.Select(x => x.Tag).ShouldBe([Booking]);
    }

    [Fact]
    public void a_command_member_a_folded_event_carries_is_still_read()
    {
        // CheckedOut carries the guest's email as a [DcbTag], so the code can read the boundary by it
        slice(derived(), nameof(CheckOut)).Reads.Select(x => x.Tag).ShouldBe([Booking, Email]);
    }

    [Fact]
    public void no_disagreement_when_the_declaration_and_the_code_agree()
    {
        var model = merged(m => m.Command<RecordFolioSent>()
            .Decides<FolioSentDecision>().ByTag<BookingId>(nameof(RecordFolioSent.BookingId))
            .Emits<FolioSent>().TaggedBy<BookingId>());

        disagreements(slice(model, nameof(RecordFolioSent))).ShouldBeEmpty();
    }

    [Fact]
    public void still_a_disagreement_for_a_real_mismatch()
    {
        // Declared as deciding by the email, which nothing the boundary folds carries
        var model = merged(m => m.Command<RecordFolioSent>()
            .Decides<FolioSentDecision>().ByTag<GuestEmail>(nameof(RecordFolioSent.Email))
            .Emits<FolioSent>().TaggedBy<BookingId>());

        disagreements(slice(model, nameof(RecordFolioSent))).ShouldNotBeEmpty();
    }
}

public readonly record struct BookingId(Guid Value);

public readonly record struct GuestEmail(string Value);

public record RecordFolioSent(BookingId BookingId, GuestEmail Email, string MessageId);

public record FolioSettled([property: DcbTag] BookingId BookingId, decimal Total);

public record FolioSent([property: DcbTag] BookingId BookingId, GuestEmail Email, string MessageId);

public class FolioSentDecision
{
    public bool Settled { get; private set; }
    public bool Sent { get; private set; }

    public void Apply(FolioSettled _) => Settled = true;
    public void Apply(FolioSent _) => Sent = true;
}

public class RecordFolioSentHandler
{
    public static EventTagQuery Load(RecordFolioSent command) => EventTagQuery.For(command.BookingId);

    public static FolioSent? Handle(RecordFolioSent command, [DcbModel] FolioSentDecision? decision)
        => decision is { Settled: true, Sent: false } ? new FolioSent(command.BookingId, command.Email, command.MessageId) : null;
}

public record CheckOut(BookingId BookingId, GuestEmail Email);

public record CheckedOut([property: DcbTag] BookingId BookingId, [property: DcbTag] GuestEmail Email);

public class CheckOutDecision
{
    public bool CheckedOut { get; private set; }

    public void Apply(CheckedOut _) => CheckedOut = true;
}

public class CheckOutHandler
{
    public static EventTagQuery Load(CheckOut command) => EventTagQuery.For(command.BookingId);

    public static CheckedOut? Handle(CheckOut command, [DcbModel] CheckOutDecision? decision)
        => decision is { CheckedOut: false } ? new CheckedOut(command.BookingId, command.Email) : null;
}
