using System.Diagnostics;
using JasperFx.Events;
using JasperFx.Events.Tags;
using Shouldly;
using Wolverine.Runtime;
using Xunit;

namespace CoreTests.Runtime;

public record Dcb6054CourseId(string Value);

/// <summary>
/// GH-6054. A save refused with a DcbConcurrencyException says on the handler's activity which boundary it was refused
/// over, whether or not exceptions themselves are recorded on spans, and only once however many catch blocks see it.
/// </summary>
public class dcb_conflict_on_the_activity_6054
{
    private static Activity recordedActivity()
    {
        var activity = new Activity("handler");
        activity.ActivityTraceFlags = ActivityTraceFlags.Recorded;
        activity.IsAllDataRequested = true;
        return activity.Start();
    }

    private static DcbConcurrencyException conflict() =>
        new(EventTagQuery.For(new Dcb6054CourseId("C-12")).AndEventsOfType<string>(), 41);

    [Fact]
    public void a_wrapped_conflict_adds_the_conflict_event_once()
    {
        using var activity = recordedActivity();
        var exception = new InvalidOperationException("save failed", conflict());

        activity.RecordException(exception, enabled: false);
        activity.RecordException(exception, enabled: true);

        var recorded = activity.Events.Where(x => x.Name == WolverineTracing.DcbBoundaryConflict)
            .ShouldHaveSingleItem().Tags.ToDictionary(x => x.Key, x => x.Value);

        recorded[WolverineTracing.DcbQueryTags].ShouldBe($"{nameof(Dcb6054CourseId)}={new Dcb6054CourseId("C-12")}");
        recorded[WolverineTracing.DcbQueryEventTypes].ShouldBe(nameof(String));
        recorded[WolverineTracing.DcbBoundaryLastSeenSequence].ShouldBe(41L);
    }

    [Fact]
    public void any_other_exception_adds_no_conflict_event()
    {
        using var activity = recordedActivity();

        activity.RecordException(new InvalidOperationException("boom"), enabled: true);

        activity.Events.ShouldNotContain(x => x.Name == WolverineTracing.DcbBoundaryConflict);
    }
}
