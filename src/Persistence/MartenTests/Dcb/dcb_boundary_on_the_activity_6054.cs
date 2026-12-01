using System.Collections.Concurrent;
using System.Diagnostics;
using IntegrationTests;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.Resources;
using Marten;
using MartenTests.Dcb.University;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace MartenTests.Dcb;

/// <summary>
/// GH-6054. When Wolverine's generated code loads a Dynamic Consistency Boundary, the handler's activity says which
/// events the decision was folded over, so a trace can answer what a surprising decision or a refused save saw.
/// </summary>
public class dcb_boundary_on_the_activity_6054 : IAsyncLifetime
{
    private const string SchemaName = "dcb_activity_6054";

    private readonly ConcurrentQueue<Activity> _activities = new();
    private readonly ActivityListener _listener;
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public dcb_boundary_on_the_activity_6054()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Wolverine",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => _activities.Enqueue(activity)
        };

        ActivitySource.AddActivityListener(_listener);
    }

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"DROP SCHEMA IF EXISTS {SchemaName} CASCADE;";
            await cmd.ExecuteNonQueryAsync();
        }

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = SchemaName;

                        m.Events.RegisterTagType<StudentId>("student").ForAggregate<SubscriptionState>();
                        m.Events.RegisterTagType<CourseId>("course").ForAggregate<SubscriptionState>();
                        m.Events.RegisterTagType<FacultyId>("faculty");
                        m.Projections.LiveStreamAggregation<SubscriptionState>();

                        m.Events.AddEventType<CourseCreated>();
                        m.Events.AddEventType<CourseCapacityChanged>();
                        m.Events.AddEventType<StudentEnrolledInFaculty>();
                        m.Events.AddEventType<StudentSubscribedToCourse>();
                        m.Events.AddEventType<StudentUnsubscribedFromCourse>();

                        m.Events.StreamIdentity = StreamIdentity.AsString;
                        m.DisableNpgsqlLogging = true;
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(BoundaryModelSubscribeStudentHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        theStore = theHost.Services.GetRequiredService<IDocumentStore>();
    }

    public async ValueTask DisposeAsync()
    {
        _listener.Dispose();
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task the_handler_activity_records_the_boundary_it_loaded()
    {
        var courseId = CourseId.Random();
        var studentId = StudentId.Random();

        await using (var session = theStore.LightweightSession())
        {
            var courseCreated = session.Events.BuildEvent(
                new CourseCreated(FacultyId.Default, courseId, "Math 101", 10));
            courseCreated.WithTag(courseId);
            session.Events.Append(courseId.Value, courseCreated);

            var enrolled = session.Events.BuildEvent(
                new StudentEnrolledInFaculty(FacultyId.Default, studentId, "Alice", "Smith"));
            enrolled.WithTag(studentId);
            session.Events.Append(studentId.Value, enrolled);

            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        long[] seeded;
        await using (var query = theStore.QuerySession())
        {
            var events = await query.Events.QueryByTagsAsync(
                new EventTagQuery().Or<CourseId>(courseId).Or<StudentId>(studentId),
                TestContext.Current.CancellationToken);
            seeded = events.Select(x => x.Sequence).OrderBy(x => x).ToArray();
        }

        await theHost.InvokeMessageAndWaitAsync(new BoundaryModelSubscribeStudentToCourse(studentId, courseId));

        var loaded = _activities.SelectMany(x => x.Events)
            .Where(x => x.Name == WolverineTracing.DcbBoundaryLoaded)
            .Select(x => x.Tags.ToDictionary(t => t.Key, t => t.Value))
            .Single(x => ((string)x[WolverineTracing.DcbQueryTags]!).Contains(courseId.Value));

        loaded[WolverineTracing.DcbAggregateType].ShouldBe(typeof(SubscriptionState).FullName);
        loaded[WolverineTracing.DcbBoundaryEventCount].ShouldBe(2);
        loaded[WolverineTracing.DcbBoundarySequences].ShouldBe(string.Join(",", seeded));
        loaded[WolverineTracing.DcbBoundarySequencesTruncated].ShouldBe(false);
        ((long)loaded[WolverineTracing.DcbBoundaryLastSeenSequence]!).ShouldBeGreaterThanOrEqualTo(seeded.Max());

        ((string)loaded[WolverineTracing.DcbQueryTags]!).ShouldContain($"{nameof(StudentId)}=");
        ((string)loaded[WolverineTracing.DcbQueryEventTypes]!).ShouldContain(nameof(CourseCreated));
        ((string)loaded[WolverineTracing.DcbQueryEventTypes]!).ShouldContain(nameof(StudentEnrolledInFaculty));
    }
}
