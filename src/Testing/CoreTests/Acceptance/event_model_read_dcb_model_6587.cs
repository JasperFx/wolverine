using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModel6587;

// GH-6587: a [ReadDcbModel] parameter (GH-6574) is a model the slice READS, folded from the events its tag query
// matches, the way a [ReadModel] / [ReadAggregate] parameter is. It is never a boundary model: nothing is opened
// for writing. Before the fix EventModelRoles did not know the attribute, so the slice read nothing.
public class event_model_read_dcb_model_6587
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    [Fact]
    public void a_read_dcb_model_parameter_is_a_model_the_slice_reads_from()
    {
        var chain = chainFor<GetRosterHandler>(x => GetRosterHandler.Handle(null!, null!));
        var slice = EventModelRoles.ForHandlerChain(chain);

        slice.ReadsFrom.Select(x => x.Name).ShouldBe([nameof(CourseRoster)]);
        slice.ReadModelTypes.ShouldBeEmpty("the slice reads CourseRoster; it does not produce it");
        slice.AggregateTypes.ShouldBeEmpty();
        slice.EmittedEvents.ShouldBeEmpty();
        slice.Reads.ShouldBeEmpty("a read-only DCB load opens no consistency boundary");
        slice.PublishedMessages.Select(x => x.Name).ShouldBe([nameof(RosterView)]);

        var aggregate = EventModelRoles.AggregatesFor(chain).ShouldHaveSingleItem();
        aggregate.Type.Name.ShouldBe(nameof(CourseRoster));
        aggregate.Kind.ShouldBe(AggregateKind.ReadAggregate);
        aggregate.AppliedEvents.Select(x => x.Name).ShouldBe([nameof(StudentEnrolled), nameof(StudentWithdrew)]);
    }

    [Fact]
    public void reads_the_same_as_a_read_model_parameter()
    {
        var dcb = EventModelRoles.ForHandlerChain(chainFor<GetRosterHandler>(x => GetRosterHandler.Handle(null!, null!)));
        var read = EventModelRoles.ForHandlerChain(chainFor<GetRosterByIdHandler>(x => GetRosterByIdHandler.Handle(null!, null!)));

        dcb.ReadsFrom.Select(x => x.Name).ShouldBe(read.ReadsFrom.Select(x => x.Name));
        dcb.Pattern.ShouldBe(read.Pattern);
    }

    [Fact]
    public void the_matched_events_list_names_no_model()
    {
        var slice = EventModelRoles.ForHandlerChain(
            chainFor<GetRosterHistoryHandler>(x => GetRosterHistoryHandler.Handle(null!, null!)));

        slice.ReadsFrom.ShouldBeEmpty();
        slice.AggregateTypes.ShouldBeEmpty();
    }

    [Fact]
    public void a_nullable_model_reads_the_model_type()
    {
        var slice = EventModelRoles.ForHandlerChain(
            chainFor<GetSeatCountHandler>(x => GetSeatCountHandler.Handle(null!, null)));

        slice.ReadsFrom.Select(x => x.Name).ShouldBe([nameof(SeatCount)]);
    }
}

#region sample types for GH-6587

public record CourseId(string Value);
public record StudentEnrolled([property: DcbTag] CourseId Course, string Student);
public record StudentWithdrew([property: DcbTag] CourseId Course, string Student);
public record GetRoster(CourseId Course);
public record GetRosterById(string Id);
public record GetRosterHistory(CourseId Course);
public record GetSeatCount(CourseId Course);
public record RosterView(int Count);

public class CourseRoster
{
    public string Id { get; set; } = null!;
    public int Count { get; set; }
    public void Apply(StudentEnrolled e) => Count++;
    public void Apply(StudentWithdrew e) => Count--;
}

public struct SeatCount
{
    public int Seats { get; set; }
    public void Apply(StudentEnrolled e) => Seats++;
}

public class GetRosterHandler
{
    public static EventTagQuery Load(GetRoster query) => EventTagQuery.For(query.Course);

    public static RosterView Handle(GetRoster query, [ReadDcbModel] CourseRoster roster) => new(roster.Count);
}

public class GetRosterByIdHandler
{
    public static RosterView Handle(GetRosterById query, [ReadModel] CourseRoster roster) => new(roster.Count);
}

public class GetRosterHistoryHandler
{
    public static EventTagQuery Load(GetRosterHistory query) => EventTagQuery.For(query.Course);

    public static RosterView Handle(GetRosterHistory query, [ReadDcbModel] IReadOnlyList<IEvent> events) => new(events.Count);
}

public class GetSeatCountHandler
{
    public static EventTagQuery Load(GetSeatCount query) => EventTagQuery.For(query.Course);

    public static RosterView Handle(GetSeatCount query, [ReadDcbModel] SeatCount? seats) => new(seats?.Seats ?? 0);
}

#endregion
