using JasperFx.Descriptors;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModel6728;

// GH-6728 (jasperfx#1445): the derived Event Model says which events a DCB boundary reads, as the events the handler's
// [DcbModel] model folds -- its Apply, Create, Evolve and ShouldDelete parameter types -- on every read of that model.
// A fold the reflection cannot list (Evolve(object), a batch, an interface, no fold methods at all) is "unknown". Tags
// still come from the command's members. A declared .ByTag<...>(...).Of<...>() is compared with it, and where they
// differ the slice carries a boundary disagreement, which describe-event-model and the export report.
public class event_model_dcb_boundary_event_types_6728
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    private static IEnumerable<HandlerChain> hotel()
    {
        yield return chainFor<BookRoomHandler>(x => BookRoomHandler.Handle(null!, null));
        yield return chainFor<BookSuiteHandler>(x => BookSuiteHandler.Handle(null!, null));
        yield return chainFor<EvolveRoomHandler>(x => EvolveRoomHandler.Handle(null!, null));
        yield return chainFor<EvolveByEventHandler>(x => EvolveByEventHandler.Handle(null!, null));
        yield return chainFor<BatchRoomHandler>(x => BatchRoomHandler.Handle(null!, null));
        yield return chainFor<ProjectRoomHandler>(x => ProjectRoomHandler.Handle(null!, null));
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

    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("hotel").WithProvenance(EventModelProvenance.Declared);
    }

    // The declaration and the code, merged the way the application's Event Model is assembled
    private static EventModelDescriptor merged(Action<EventModelBuilder> configure)
        => EventModelDescriptor.Merge("hotel", [declared(configure), derived()]);

    private static EventModelSliceDescriptor slice(EventModelDescriptor model, string name) => model.Slices.Single(x => x.Name == name);

    private static string[] names(IEnumerable<TypeDescriptor>? types) => (types ?? []).Select(x => x.Name).ToArray();

    // ---------------------------------------------------------------- the derived event types

    [Fact]
    public void the_derived_event_types_are_what_the_boundary_model_folds()
    {
        var reads = slice(derived(), nameof(BookRoom)).Reads;

        // Every read of the model carries them, whichever tag it reads by. IEvent<RoomBooked> is RoomBooked, and a
        // ShouldDelete folds its event too
        reads.Select(x => x.Tag).ShouldBe(["roomNo", "guestKey"]);
        foreach (var read in reads)
        {
            names(read.DerivedEventTypes).ShouldBe([nameof(RoomAdded), nameof(RoomBooked), nameof(RoomRetired)]);
            read.DerivedEventTypesUnknown.ShouldBeFalse();
            read.HasDerivedEventTypes.ShouldBeTrue();

            // The declared side stays empty: the code never declares a narrowing
            read.EventTypes.ShouldBeEmpty();
        }
    }

    [Fact]
    public void the_tags_are_still_read_from_the_commands_members()
    {
        slice(derived(), nameof(BookRoom)).Reads.Select(x => (x.Tag, x.Member)).ShouldBe(
        [
            ("roomNo", nameof(BookRoom.Room)),
            ("guestKey", nameof(BookRoom.Guest))
        ]);
    }

    [Fact]
    public void a_model_folds_what_it_inherits_too()
    {
        EventModelRoles.BoundaryFoldOf(typeof(SuiteAvailability)).EventTypes.Select(x => x.Name)
            .ShouldBe([nameof(CheckedOut), nameof(RoomAdded), nameof(RoomBooked), nameof(RoomRetired)], ignoreOrder: true);

        names(slice(derived(), nameof(BookSuite)).Reads[0].DerivedEventTypes).ShouldContain(nameof(CheckedOut));
    }

    [Theory]
    [InlineData(nameof(EvolveRoom))] // Evolve(object)
    [InlineData(nameof(EvolveByEvent))] // Evolve(TModel, IEvent)
    [InlineData(nameof(BatchRoom))] // Apply(IReadOnlyList<IEvent>)
    [InlineData(nameof(ProjectRoom))] // no fold method at all: something else folds it
    public void a_fold_the_code_does_not_name_is_unknown(string command)
    {
        foreach (var read in slice(derived(), command).Reads)
        {
            read.DerivedEventTypesUnknown.ShouldBeTrue();
            read.DerivedEventTypes.ShouldBeNull();
            read.HasDerivedEventTypes.ShouldBeFalse();
        }
    }

    [Fact]
    public void an_interface_event_parameter_is_unknown()
    {
        EventModelRoles.BoundaryFoldOf(typeof(AnyRoomEventAvailability)).Unknown.ShouldBeTrue();
    }

    [Fact]
    public void describe_event_model_prints_what_the_code_folds()
    {
        var text = EventModelReport.Plain(derived()).ReplaceLineEndings("\n");

        text.ShouldContain("boundary reads: RoomAvailability (model) folds [RoomAdded, RoomBooked, RoomRetired] by roomNo from Room; " +
                           "RoomAvailability (model) folds [RoomAdded, RoomBooked, RoomRetired] by guestKey from Guest");

        // An unknown fold prints the read as it always did
        text.ShouldContain("boundary reads: EvolvingAvailability (model) by roomNo from Room; EvolvingAvailability (model) by guestKey from Guest");
    }

    [Fact]
    public void the_export_carries_the_derived_event_types()
    {
        var json = WolverineEventModelExport.ToJson(derived());

        json.ShouldContain("\"derivedEventTypes\"");
        json.ShouldContain("\"derivedEventTypesUnknown\": true");

        var back = WolverineEventModelExport.FromJson(json).ShouldNotBeNull();
        names(slice(back, nameof(BookRoom)).Reads[0].DerivedEventTypes).ShouldBe([nameof(RoomAdded), nameof(RoomBooked), nameof(RoomRetired)]);
        slice(back, nameof(EvolveRoom)).Reads[0].DerivedEventTypesUnknown.ShouldBeTrue();
    }

    // ---------------------------------------------------------------- compared with the declaration

    private static void agreeing(EventModelBuilder m)
        => m.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides<RoomAvailability>()
            .ByTag<BookRoom, RoomNo>(x => x.Room).Of<RoomAdded, RoomBooked, RoomRetired>()
            .ByTag<BookRoom, GuestKey>(x => x.Guest).Of<RoomBooked>()
            .Emits<RoomBooked>();

    private static void disagreeing(EventModelBuilder m)
        => m.Command<BookRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides<RoomAvailability>()
            // RoomAvailability folds RoomRetired, which this does not name, and does not fold CheckedOut, which it does
            .ByTag<BookRoom, RoomNo>(x => x.Room).Of<RoomAdded, RoomBooked, CheckedOut>()
            .ByTag<BookRoom, GuestKey>(x => x.Guest).Of<RoomBooked>()
            .Emits<RoomBooked>();

    [Fact]
    public void a_declaration_the_code_agrees_with_raises_nothing()
    {
        var model = merged(agreeing);
        var bookRoom = slice(model, nameof(BookRoom));

        bookRoom.BoundaryDisagreements.ShouldBeEmpty();

        // Both sides are on the read: the declared narrowing and what the code folds
        var read = bookRoom.Reads.Single(x => x.Tag == "roomNo");
        names(read.EventTypes).ShouldBe([nameof(RoomAdded), nameof(RoomBooked), nameof(RoomRetired)]);
        names(read.DerivedEventTypes).ShouldBe([nameof(RoomAdded), nameof(RoomBooked), nameof(RoomRetired)]);

        // The declared narrowing is what the read prints
        EventModelReport.Plain(model).ReplaceLineEndings("\n")
            .ShouldContain("boundary reads: RoomAvailability (model) reads [RoomAdded, RoomBooked, RoomRetired] by roomNo from Room; " +
                           "RoomAvailability (model) reads [RoomBooked] by guestKey from Guest");
    }

    [Fact]
    public void a_declaration_the_code_does_not_read_is_a_boundary_disagreement()
    {
        var hotspot = slice(merged(disagreeing), nameof(BookRoom)).BoundaryDisagreements.ShouldHaveSingleItem();

        hotspot.Origin.ShouldBe(HotspotOrigin.SourceDisagreement);
        hotspot.Role.ShouldBe(EventModelRole.Reads);
        hotspot.BoundaryReadType.ShouldBe(nameof(RoomAvailability));
        hotspot.Text.ShouldContain("the code reads RoomRetired, which the declaration does not name");
        hotspot.Text.ShouldContain("the declaration names CheckedOut, which the code does not read");
    }

    [Fact]
    public void describe_event_model_prints_the_boundary_disagreement_with_the_slices_hotspots()
    {
        var model = merged(disagreeing);
        var text = EventModelReport.Plain(model).ReplaceLineEndings("\n");

        text.ShouldContain("SourceDisagreement: Boundary of RoomAvailability by roomNo, guestKey: the code reads RoomRetired, " +
                           "which the declaration does not name; the declaration names CheckedOut, which the code does not read");

        // --hotspots-only keeps the slice for it, and a slice whose boundary agrees is not kept for one
        EventModelReport.Plain(model, new EventModelReportFilter(null, null, true)).ShouldContain("Boundary of RoomAvailability");
        EventModelReport.HotspotsOf(slice(merged(agreeing), nameof(BookRoom)), merged(agreeing))
            .ShouldNotContain(x => x.Text.StartsWith("Boundary of"));
    }

    [Fact]
    public void the_export_carries_the_boundary_disagreement()
    {
        var json = WolverineEventModelExport.ToJson(merged(disagreeing));

        json.ShouldContain("\"boundaryDisagreements\"");
        json.ShouldContain("the declaration names CheckedOut, which the code does not read");
    }

    [Fact]
    public void an_unknown_fold_raises_no_disagreement()
    {
        // EvolvingAvailability folds through Evolve(object), so nothing says it does not read what is declared
        var model = merged(m => m.Command<EvolveRoom>().TriggeredBy(TriggerKind.MessageHandler)
            .Decides<EvolvingAvailability>()
            .ByTag<EvolveRoom, RoomNo>(x => x.Room).Of<RoomAdded>()
            .ByTag<EvolveRoom, GuestKey>(x => x.Guest).Of<RoomBooked>());

        slice(model, nameof(EvolveRoom)).BoundaryDisagreements.ShouldBeEmpty();
    }
}

#region sample types for GH-6728

/// <summary>A room, by its number.</summary>
public record RoomNo(int Value);

/// <summary>A guest, by email.</summary>
public record GuestKey(string Value);

public record BookRoom(RoomNo Room, GuestKey Guest);
public record BookSuite(RoomNo Room, GuestKey Guest);
public record EvolveRoom(RoomNo Room, GuestKey Guest);
public record EvolveByEvent(RoomNo Room, GuestKey Guest);
public record BatchRoom(RoomNo Room, GuestKey Guest);
public record ProjectRoom(RoomNo Room, GuestKey Guest);

public interface IRoomEvent;

public record RoomAdded([property: DcbTag] RoomNo Room) : IRoomEvent;
public record RoomBooked(Guid BookingId, [property: DcbTag] RoomNo Room, [property: DcbTag] GuestKey Guest) : IRoomEvent;
public record CheckedOut(Guid BookingId, [property: DcbTag] RoomNo Room) : IRoomEvent;
public record RoomRetired([property: DcbTag] RoomNo Room) : IRoomEvent;

// Folds RoomAdded, RoomBooked (through IEvent<T>) and RoomRetired (through ShouldDelete)
public class RoomAvailability
{
    public void Apply(RoomAdded e) { }
    public void Apply(IEvent<RoomBooked> e) { }
    public bool ShouldDelete(RoomRetired e) => true;
}

// And CheckedOut, besides what it inherits
public class SuiteAvailability : RoomAvailability
{
    public void Apply(CheckedOut e) { }
}

public class EvolvingAvailability
{
    public void Evolve(object e) { }
}

public class EvolvingByEventAvailability
{
    public static EvolvingByEventAvailability Evolve(EvolvingByEventAvailability state, IEvent e) => state;
}

public class BatchAvailability
{
    public void Apply(IReadOnlyList<IEvent> events) { }
}

// Folded by a registered projection, with no fold method of its own
public class ProjectedAvailability;

public class AnyRoomEventAvailability
{
    public void Apply(RoomAdded e) { }
    public void Apply(IRoomEvent e) { }
}

public class BookRoomHandler
{
    public static EventTagQuery Load(BookRoom command) => EventTagQuery.For(command.Room).Or(command.Guest);

    public static RoomBooked Handle(BookRoom command, [DcbModel] RoomAvailability? availability) => new(Guid.NewGuid(), command.Room, command.Guest);
}

public class BookSuiteHandler
{
    public static EventTagQuery Load(BookSuite command) => EventTagQuery.For(command.Room).Or(command.Guest);

    public static void Handle(BookSuite command, [DcbModel] SuiteAvailability? availability) { }
}

public class EvolveRoomHandler
{
    public static EventTagQuery Load(EvolveRoom command) => EventTagQuery.For(command.Room).Or(command.Guest);

    public static void Handle(EvolveRoom command, [DcbModel] EvolvingAvailability? availability) { }
}

public class EvolveByEventHandler
{
    public static EventTagQuery Load(EvolveByEvent command) => EventTagQuery.For(command.Room).Or(command.Guest);

    public static void Handle(EvolveByEvent command, [DcbModel] EvolvingByEventAvailability? availability) { }
}

public class BatchRoomHandler
{
    public static EventTagQuery Load(BatchRoom command) => EventTagQuery.For(command.Room).Or(command.Guest);

    public static void Handle(BatchRoom command, [DcbModel] BatchAvailability? availability) { }
}

public class ProjectRoomHandler
{
    public static EventTagQuery Load(ProjectRoom command) => EventTagQuery.For(command.Room).Or(command.Guest);

    public static void Handle(ProjectRoom command, [DcbModel] ProjectedAvailability? availability) { }
}

#endregion
