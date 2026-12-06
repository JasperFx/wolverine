using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Marten.Events.Aggregation;
using Wolverine.Persistence.EventSourcing;

namespace MartenTests.Dcb.ImpliedTags;

// GH-6207: a workshop sign-up whose events are tagged without a single WithTag call at the append site. Every tag
// comes from the event itself: a [DcbTag] member, a tag rule, or both.

#region sample_marten_implied_dcb_tags_events

public record WorkshopId(Guid Value);

public record AttendeeId(Guid Value);

// Tagged through [DcbTag] members only
public record WorkshopScheduled([property: DcbTag] WorkshopId Workshop, int Capacity);

public record WorkshopExtended([property: DcbTag] WorkshopId Workshop, int ExtraSeats);

// Tagged through a tag rule only: the attendee is a plain Guid, which no [DcbTag] member could tag
public record AttendeeRegistered(Guid Attendee, string Name);

public record AttendeeCheckedIn(Guid Attendee);

// Both: [DcbTag] tags the workshop, a tag rule tags the attendee
public record SeatReserved([property: DcbTag] WorkshopId Workshop, Guid Attendee);

#endregion

[BoundaryAggregate]
public partial class SeatAllocation
{
    public bool Scheduled { get; private set; }
    public int Capacity { get; private set; }
    public int Reserved { get; private set; }
    public bool Registered { get; private set; }
    public bool CheckedIn { get; private set; }

    public void Apply(WorkshopScheduled e)
    {
        Scheduled = true;
        Capacity = e.Capacity;
    }

    public void Apply(WorkshopExtended e) => Capacity += e.ExtraSeats;
    public void Apply(SeatReserved e) => Reserved++;
    public void Apply(AttendeeRegistered e) => Registered = true;
    public void Apply(AttendeeCheckedIn e) => CheckedIn = true;
}

// A decision over events tagged only through [DcbTag] members
public record ExtendWorkshop(WorkshopId Workshop, int ExtraSeats);

public static class ExtendWorkshopHandler
{
    public static EventTagQuery Load(ExtendWorkshop command)
        => EventTagQuery.For(command.Workshop).AndEventsOfType<WorkshopScheduled, WorkshopExtended>();

    public static WorkshopExtended Handle(ExtendWorkshop command, [DcbModel] SeatAllocation? allocation)
        => allocation is { Scheduled: true }
            ? new WorkshopExtended(command.Workshop, command.ExtraSeats)
            : throw new InvalidOperationException("The workshop was never scheduled");
}

// A decision over events tagged only through a tag rule
public record CheckInAttendee(AttendeeId Attendee);

public static class CheckInAttendeeHandler
{
    public static EventTagQuery Load(CheckInAttendee command)
        => EventTagQuery.For(command.Attendee).AndEventsOfType<AttendeeRegistered, AttendeeCheckedIn>();

    public static AttendeeCheckedIn Handle(CheckInAttendee command, [DcbModel] SeatAllocation? allocation)
    {
        if (allocation is not { Registered: true }) throw new InvalidOperationException("The attendee never registered");
        if (allocation.CheckedIn) throw new InvalidOperationException("The attendee already checked in");

        return new AttendeeCheckedIn(command.Attendee.Value);
    }
}

#region sample_marten_implied_dcb_tags_handler

// A decision over both: the workshop's events are tagged by [DcbTag], the attendee's by a tag rule, and the
// SeatReserved it appends gets both tags the same way, with no WithTag anywhere
public record ReserveSeat(WorkshopId Workshop, AttendeeId Attendee);

public static class ReserveSeatHandler
{
    public static EventTagQuery Load(ReserveSeat command)
        => EventTagQuery.For(command.Workshop).AndEventsOfType<WorkshopScheduled, WorkshopExtended, SeatReserved>()
            .Or(command.Attendee).AndEventsOfType<AttendeeRegistered>();

    public static SeatReserved Handle(ReserveSeat command, [DcbModel] SeatAllocation? allocation)
    {
        if (allocation is not { Scheduled: true }) throw new InvalidOperationException("The workshop was never scheduled");
        if (!allocation.Registered) throw new InvalidOperationException("The attendee never registered");
        if (allocation.Reserved >= allocation.Capacity) throw new InvalidOperationException("The workshop is full");

        return new SeatReserved(command.Workshop, command.Attendee.Value);
    }
}

#endregion

// Event forwarding hands a handler the committed event with the tags the store implied
public static class SeatReservedForwardedHandler
{
    public static void Handle(IEvent<SeatReserved> e)
    {
    }
}

#region sample_marten_implied_dcb_tags_discovered_tag_type

// RoomId is never registered as a tag type: Marten discovers it from the identity of RoomScheduleProjection
public readonly record struct RoomId(Guid Value);

public record RoomOpened([property: DcbTag] RoomId Room, int Sessions);

public record RoomBooked([property: DcbTag] RoomId Room, string Title);

public class RoomSchedule
{
    public RoomId Id { get; set; }
    public int Sessions { get; set; }
    public int Booked { get; set; }

    public void Apply(RoomOpened e) => Sessions = e.Sessions;
    public void Apply(RoomBooked e) => Booked++;
}

public partial class RoomScheduleProjection : SingleStreamProjection<RoomSchedule, RoomId>;

#endregion

[BoundaryAggregate]
public partial class RoomAvailability
{
    public int Sessions { get; private set; }
    public int Booked { get; private set; }

    public void Apply(RoomOpened e) => Sessions = e.Sessions;
    public void Apply(RoomBooked e) => Booked++;
}

public record BookRoom(RoomId Room, string Title);

public static class BookRoomHandler
{
    public static EventTagQuery Load(BookRoom command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    public static RoomBooked Handle(BookRoom command, [DcbModel] RoomAvailability? room)
        => room is not null && room.Booked < room.Sessions
            ? new RoomBooked(command.Room, command.Title)
            : throw new InvalidOperationException("The room has no free session");
}
