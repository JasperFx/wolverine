using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Tags;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModel6189;

// GH-6189 (jasperfx#1342): an event type can declare its DCB tags with [DcbTag], and the store tags the event from
// those members wherever it is built. The derived rung reports the same tags the store will write.
public class event_model_dcb_tag_members_6189
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    [Fact]
    public void a_dcb_tag_member_is_reported_even_when_a_plain_property_has_the_same_tag_type()
    {
        var derivation = new EventModelDerivation
        {
            TagTypes = [TagTypeRegistration.Create<CourseId6189>(), TagTypeRegistration.Create<StudentId6189>()]
        };

        var slice = EventModelRoles.ForHandlerChain(
            chainFor<UpdateRosterHandler>(x => UpdateRosterHandler.Handle(null!, null!)), derivation);

        // Course and PreviousCourse are both CourseId6189, so inference alone would tag the event by neither.
        // [DcbTag] on Course is what the store tags it with
        slice.TagsFor(slice.EmittedEvents.Single()).ShouldBe(["studentId6189", "courseId6189"], ignoreOrder: true);
    }

    [Fact]
    public void dcb_tag_members_are_reported_without_a_registry_on_a_slice_that_loads_no_boundary()
    {
        var slice = EventModelRoles.ForHandlerChain(
            chainFor<UpdateRosterHandler>(x => UpdateRosterHandler.Handle(null!, null!)));

        slice.TagsFor(slice.EmittedEvents.Single()).ShouldBe(["studentId6189", "courseId6189"], ignoreOrder: true);
    }

    [Fact]
    public void an_event_without_dcb_tag_members_is_unchanged_without_a_registry()
    {
        var slice = EventModelRoles.ForHandlerChain(
            chainFor<RenameRosterHandler>(x => RenameRosterHandler.Handle(null!, null!)));

        slice.EventTags.ShouldBeEmpty();
    }
}

public record CourseId6189(Guid Value);
public record StudentId6189(Guid Value);

public record UpdateRoster(StudentId6189 Student, CourseId6189 Course, CourseId6189 PreviousCourse);

public record RosterUpdated(
    [property: DcbTag] StudentId6189 Student,
    [property: DcbTag] CourseId6189 Course,
    CourseId6189 PreviousCourse,
    string Note);

public record RenameRoster(CourseId6189 Course, string Name);
public record RosterRenamed(CourseId6189 Course, string Name);

public class RosterState
{
    public int Count { get; set; }
}

public class UpdateRosterHandler
{
    public static RosterUpdated Handle(UpdateRoster command, [WriteModel] RosterState state)
        => new(command.Student, command.Course, command.PreviousCourse, "moved");
}

public class RenameRosterHandler
{
    public static RosterRenamed Handle(RenameRoster command, [WriteModel] RosterState state)
        => new(command.Course, command.Name);
}
