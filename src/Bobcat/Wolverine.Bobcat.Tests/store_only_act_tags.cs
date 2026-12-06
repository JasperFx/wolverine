using Bobcat;
using Bobcat.CritterStack;
using Bobcat.Engine;
using JasperFx.Events.Tags;

namespace Wolverine.Bobcat.Tests.ImpliedTags;

// GH-6238: a store-only act -- an application appending straight through the event store, with no message bus in the
// act -- is read back from the store with every event's Dynamic Consistency Boundary tags (EventQuery.IncludeTags), so a
// step that judges tags judges them instead of refusing. A CritterStackSpec, the base class a store-only suite derives
// from, over the course domain of implied_dcb_tags, on Marten, Polecat and Fisher.

public abstract class store_only_act_tags<THost>(THost app) : CritterStackSpec(app.Host) where THost : CourseHost
{
    private readonly CourseId theCourse = new(Guid.NewGuid());
    private readonly LearnerId theLearner = new(Guid.NewGuid());

    // The act: what an application does when it appends through the store's own abstractions. The store tags the
    // SeatTaken itself, with the course from its [DcbTag] member and the learner from its tag rule
    private static Func<IServiceProvider, Task> takingASeat(Guid stream, CourseId course, LearnerId learner)
        => services => EventStoreAuthoring.AppendAsync(services.EventStore(), null!, stream, [new SeatTaken(course, learner.Value)]);

    #region sample_bobcat_store_only_act_reads_tags_back

    [Fact]
    public async Task a_store_only_act_is_judged_on_the_tags_the_store_appended()
    {
        var course = Guid.NewGuid();
        await GivenEvents(course, new CourseOpened(theCourse, 10));

        await WhenActing("a learner takes a seat", takingASeat(course, theCourse, theLearner));

        // Selected by the tags the store wrote, whichever stream the event landed on
        ThenEventsOn(EventTagQuery.For(theCourse), Specify<SeatTaken>().With(x => x.Learner, theLearner.Value));
        ThenEventsOn(EventTagQuery.For(theLearner), Specify<SeatTaken>());

        // Exactly these tags, in any order: a tag left out is as wrong as a wrong one
        ThenEvents(Specify<SeatTaken>().Tagged(theCourse, theLearner));
    }

    #endregion

    [Fact]
    public async Task the_act_was_read_back_from_the_store_with_its_tags()
    {
        var course = Guid.NewGuid();
        await GivenEvents(course, new CourseOpened(theCourse, 10));

        await WhenActing("a learner takes a seat", takingASeat(course, theCourse, theLearner));

        // No tracked session: what the act appended was read back from the store, tags and all
        LastAct.EventTagsKnown.ShouldBeTrue();
        LastAct.NewEvents.ShouldHaveSingleItem().Tags.ShouldNotBeNull().Select(x => x.Value)
            .ShouldBe([theCourse, theLearner], ignoreOrder: true);
    }

    [Fact]
    public async Task a_wrong_tag_fails_and_says_what_the_store_appended()
    {
        var course = Guid.NewGuid();
        var anotherCourse = new CourseId(Guid.NewGuid());
        await GivenEvents(course, new CourseOpened(theCourse, 10));

        await WhenActing("a learner takes a seat", takingASeat(course, theCourse, theLearner));

        var recording = await Recordings.RecordAsync(() =>
        {
            ThenEvents(Specify<SeatTaken>().Tagged(anotherCourse, theLearner));
            ThenEventsOn(EventTagQuery.For(anotherCourse), Specify<SeatTaken>());
            return Task.CompletedTask;
        });

        // Judged and found wrong, not refused for want of tags
        recording.Steps.Select(x => x.Status).ShouldBe([ResultStatus.failed, ResultStatus.failed]);
        var failure = recording.GatheredFailures().ShouldNotBeNull();
        failure.ShouldNotContain("does not return the tags");
        // What the store appended beside what the step named, each tag by the spec's own name for it
        failure.ShouldContain("SeatTaken: expected tags: [#anotherCourse, #theLearner], was tags: [#theCourse, #theLearner]");
        failure.ShouldContain("SeatTaken is emitted on events tagged #anotherCourse => MISSING SeatTaken()");
    }
}

// A host class of their own, so these never share a schema with implied_dcb_tags' hosts while both start
public sealed class MartenStoreOnlyCourseHost : MartenCourseHost
{
    protected override string SchemaName => "bobcat_store_only_tags";
}

public sealed class PolecatStoreOnlyCourseHost : PolecatCourseHost
{
    protected override string SchemaName => "bobcat_store_only_tags";
}

public class store_only_act_tags_on_marten(MartenStoreOnlyCourseHost app)
    : store_only_act_tags<MartenStoreOnlyCourseHost>(app), IClassFixture<MartenStoreOnlyCourseHost>;

public class store_only_act_tags_on_polecat(PolecatStoreOnlyCourseHost app)
    : store_only_act_tags<PolecatStoreOnlyCourseHost>(app), IClassFixture<PolecatStoreOnlyCourseHost>;

public class store_only_act_tags_on_fisher(FisherCourseHost app)
    : store_only_act_tags<FisherCourseHost>(app), IClassFixture<FisherCourseHost>;
