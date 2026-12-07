using IntegrationTests;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Aggregation;
using JasperFx.Events.Tags;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Wolverine.Attributes;
using Wolverine.Fisher;
using Wolverine.Marten;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Polecat;
using Fisher;
using Marten;
using Polecat;
using PolecatStore = global::Polecat.IDocumentStore;

namespace Wolverine.Bobcat.Tests.ImpliedTags;

// GH-6207: a specification over events that are tagged without naming a tag. GivenEvents and WhileActing append
// them through the store, which adds the [DcbTag] members' and the tag rules' tags; ThenEvents(...Tagged(...)) and
// ThenTheConsistencyBoundaryIs judge what the store wrote; ThenAConcurrentEventWould(Not)Conflict reads the tags a
// whole event would be appended with. On Marten, Polecat and Fisher.

// Guid-valued: Fisher serves a boundary aggregate over a Guid tag
public record CourseId(Guid Value);

public record LearnerId(Guid Value);

// The course tag from [DcbTag] members, the learner tag from a tag rule
public record CourseOpened([property: DcbTag] CourseId Course, int Seats);

public record LearnerJoined(Guid Learner, string Name);

public record SeatTaken([property: DcbTag] CourseId Course, Guid Learner);

// Tagged only with the course, and not an event type the seat decision reads
public record CourseRenamed([property: DcbTag] CourseId Course, string Title);

// Neither a [DcbTag] member nor a tag rule
public record CourseNoteAdded(Guid Course, string Note);

public record TakeSeat(CourseId Course, LearnerId Learner);

public record TakeSeatWithRetry(CourseId Course, LearnerId Learner);

[BoundaryAggregate]
public partial class CourseSeats
{
    public int Seats { get; private set; }
    public int Taken { get; private set; }
    public bool Joined { get; private set; }

    public void Apply(CourseOpened e) => Seats = e.Seats;
    public void Apply(SeatTaken e) => Taken++;
    public void Apply(LearnerJoined e) => Joined = true;
}

public static class TakeSeatHandler
{
    public static EventTagQuery Load(TakeSeat command) => Boundary(command.Course, command.Learner);

    public static EventTagQuery Boundary(CourseId course, LearnerId learner)
        => EventTagQuery.For(course).AndEventsOfType<CourseOpened, SeatTaken>()
            .Or(learner).AndEventsOfType<LearnerJoined>();

    public static SeatTaken Handle(TakeSeat command, [DcbModel] CourseSeats? seats) => Decide(command.Course, command.Learner, seats);

    public static SeatTaken Decide(CourseId course, LearnerId learner, CourseSeats? seats)
    {
        if (seats is not { Joined: true }) throw new InvalidOperationException("The learner never joined");
        if (seats.Taken >= seats.Seats) throw new InvalidOperationException("The course is full");
        return new SeatTaken(course, learner.Value);
    }
}

public static class TakeSeatWithRetryHandler
{
    public static EventTagQuery Load(TakeSeatWithRetry command) => TakeSeatHandler.Boundary(command.Course, command.Learner);

    [RetryNow(typeof(DcbConcurrencyException), 10, 10)]
    public static SeatTaken Handle(TakeSeatWithRetry command, [DcbModel] CourseSeats? seats)
        => TakeSeatHandler.Decide(command.Course, command.Learner, seats);
}

public abstract class CourseHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;

    // GH-6238: a schema per host class, so two test classes' hosts on one database never race on its DDL
    protected virtual string SchemaName => "bobcat_implied_tags";

    protected abstract void ConfigureStore(WolverineOptions opts);

    protected virtual Task BeforeStartAsync() => Task.CompletedTask;

    protected virtual Task AfterStartAsync() => Task.CompletedTask;

    public async ValueTask InitializeAsync()
    {
        await BeforeStartAsync();

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(TakeSeatHandler))
                    .IncludeType(typeof(TakeSeatWithRetryHandler));
                ConfigureStore(opts);
            })
            .StartAsync();

        await AfterStartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is null) return;

        await Host.StopAsync();
        Host.Dispose();
    }
}

public class MartenCourseHost : CourseHost
{
    protected override async Task BeforeStartAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var drop = conn.CreateCommand();
        drop.CommandText = $"DROP SCHEMA IF EXISTS {SchemaName} CASCADE;";
        await drop.ExecuteNonQueryAsync();
    }

    protected override void ConfigureStore(WolverineOptions opts)
        => opts.Services.AddMarten(m =>
            {
                m.Connection(Servers.PostgresConnectionString);
                m.DatabaseSchemaName = SchemaName;
                m.DisableNpgsqlLogging = true;
                m.Events.RegisterTagType<CourseId>("course").ForAggregate<CourseSeats>();
                m.Events.RegisterTagType<LearnerId>("learner").ForAggregate<CourseSeats>();
                m.Events.TagWith<LearnerJoined>(e => new LearnerId(e.Learner));
                m.Events.TagWith<SeatTaken>(e => new LearnerId(e.Learner));
            })
            .UseLightweightSessions()
            .IntegrateWithWolverine();

    protected override Task AfterStartAsync()
        => Host.Services.GetRequiredService<global::Marten.IDocumentStore>().Storage.ApplyAllConfiguredChangesToDatabaseAsync();
}

public class PolecatCourseHost : CourseHost
{
    protected override void ConfigureStore(WolverineOptions opts)
        => opts.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = SchemaName;

                // GH-5676: AfterStartAsync applies the whole schema, so the act never reads SQL Server's catalog
                m.AutoCreateSchemaObjects = AutoCreate.None;
                m.Events.RegisterTagType<CourseId>("course").ForAggregate<CourseSeats>();
                m.Events.RegisterTagType<LearnerId>("learner").ForAggregate<CourseSeats>();
                m.Events.TagWith<LearnerJoined>(e => new LearnerId(e.Learner));
                m.Events.TagWith<SeatTaken>(e => new LearnerId(e.Learner));
            })
            .UseLightweightSessions()
            .IntegrateWithWolverine();

    protected override Task AfterStartAsync()
        => ((global::Polecat.DocumentStore)Host.Services.GetRequiredService<PolecatStore>()).Database.ApplyAllConfiguredChangesToDatabaseAsync();
}

public sealed class FisherCourseHost : CourseHost
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"bobcat_implied_tags_{Guid.NewGuid():N}.db");

    protected override void ConfigureStore(WolverineOptions opts)
        => opts.Services.AddFisher(o =>
            {
                o.Connection($"Data Source={_file}");
                o.AutoCreateSchemaObjects = AutoCreate.All;
                o.Events.RegisterTagType<CourseId>("course").ForAggregate<CourseSeats>();
                o.Events.RegisterTagType<LearnerId>("learner").ForAggregate<CourseSeats>();
                o.Events.TagWith<LearnerJoined>(e => new LearnerId(e.Learner));
                o.Events.TagWith<SeatTaken>(e => new LearnerId(e.Learner));
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();
}

public abstract class implied_dcb_tags<THost>(THost app) : WolverineSpec(app.Host) where THost : CourseHost
{
    private readonly CourseId theCourse = new(Guid.NewGuid());
    private readonly LearnerId theLearner = new(Guid.NewGuid());
    private readonly LearnerId anotherLearner = new(Guid.NewGuid());

    private EventTagQuery theBoundary => TakeSeatHandler.Boundary(theCourse, theLearner);

    #region sample_bobcat_implied_dcb_tags

    [Fact]
    public async Task the_decision_and_its_event_carry_the_tags_the_store_implies()
    {
        // No Tagged(...): [DcbTag] tags the CourseOpened, the tag rule the LearnerJoined
        await GivenEvents(Guid.NewGuid(), new CourseOpened(theCourse, 10));
        await GivenEvents(Guid.NewGuid(), new LearnerJoined(theLearner.Value, "Ada"));

        await WhenReceived(new TakeSeat(theCourse, theLearner));

        // What the store wrote: the course tag from [DcbTag], the learner tag from the rule
        ThenEvents(Specify<SeatTaken>().Tagged(theCourse, theLearner));
        ThenTheConsistencyBoundaryIs(theBoundary);

        // A whole event named without tags carries the ones the store would append it with
        ThenAConcurrentEventWouldConflict(new SeatTaken(theCourse, anotherLearner.Value));
        ThenAConcurrentEventWouldConflict(new LearnerJoined(theLearner.Value, "Ada again"));
        ThenAConcurrentEventWouldNotConflict(new SeatTaken(new CourseId(Guid.NewGuid()), anotherLearner.Value));
        ThenAConcurrentEventWouldNotConflict(new CourseRenamed(theCourse, "Event Modeling 101"));
    }

    [Fact]
    public async Task a_concurrent_implicitly_tagged_append_inside_the_boundary_refuses_the_act()
    {
        await GivenEvents(Guid.NewGuid(), new CourseOpened(theCourse, 10));
        await GivenEvents(Guid.NewGuid(), new LearnerJoined(theLearner.Value, "Ada"));

        WhileActing(concurrently: new SeatTaken(theCourse, anotherLearner.Value));

        await WhenReceived(new TakeSeat(theCourse, theLearner));

        ThenRefusedWith<DcbConcurrencyException>();
    }

    #endregion

    [Fact]
    public async Task a_concurrent_implicitly_tagged_append_outside_the_boundary_does_not_disturb_the_act()
    {
        await GivenEvents(Guid.NewGuid(), new CourseOpened(theCourse, 10));
        await GivenEvents(Guid.NewGuid(), new LearnerJoined(theLearner.Value, "Ada"));

        WhileActing(concurrently: new SeatTaken(new CourseId(Guid.NewGuid()), anotherLearner.Value));

        await WhenReceived(new TakeSeat(theCourse, theLearner));

        ThenEvents(Specify<SeatTaken>().Tagged(theCourse, theLearner));
        LastAct.ConcurrentAppendLanded.ShouldBe(true);
    }

    [Fact]
    public async Task a_retry_policy_decides_again_after_a_concurrent_implicitly_tagged_append()
    {
        await GivenEvents(Guid.NewGuid(), new CourseOpened(theCourse, 10));
        await GivenEvents(Guid.NewGuid(), new LearnerJoined(theLearner.Value, "Ada"));

        WhileActing(concurrently: new SeatTaken(theCourse, anotherLearner.Value));

        await WhenReceived(new TakeSeatWithRetry(theCourse, theLearner));

        ThenRetried();
        ThenEvents(Specify<SeatTaken>().Tagged(theCourse, theLearner));
        (await TheDcbModel<CourseSeats>(theBoundary))!.Taken.ShouldBe(2);
    }

    [Fact]
    public async Task an_untagged_event_the_store_would_not_tag_is_still_refused()
    {
        await GivenEvents(Guid.NewGuid(), new CourseOpened(theCourse, 10));
        await GivenEvents(Guid.NewGuid(), new LearnerJoined(theLearner.Value, "Ada"));

        await WhenReceived(new TakeSeat(theCourse, theLearner));

        // No [DcbTag] member and no rule: either answer would say nothing about the act
        Should.Throw<ArgumentException>(() => ThenAConcurrentEventWouldConflict(new CourseNoteAdded(theCourse.Value, "bring a laptop")))
            .Message.ShouldContain("this one would get none");
    }
}

public class implied_dcb_tags_on_marten(MartenCourseHost app) : implied_dcb_tags<MartenCourseHost>(app), IClassFixture<MartenCourseHost>;

public class implied_dcb_tags_on_polecat(PolecatCourseHost app) : implied_dcb_tags<PolecatCourseHost>(app), IClassFixture<PolecatCourseHost>;

public class implied_dcb_tags_on_fisher(FisherCourseHost app) : implied_dcb_tags<FisherCourseHost>(app), IClassFixture<FisherCourseHost>;
