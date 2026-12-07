using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.Marten;

namespace MartenTests.Dcb.ImpliedTags;

// GH-6207: describe-event-model over a Marten host whose events are tagged implicitly. The tag catalogue includes
// the tag type Marten discovered from a projection identity, and an event's [DcbTag] members are reported as its
// tags (GH-6189). A typed tag rule, TagWith<TEvent, TTag>, declares its tag type, so the tag it adds is reported too
// (jasperfx#1356). An untyped rule, TagWith<TEvent>, is a delegate returning object, so its tag is still left out.
public class event_model_implied_tags_6207 : IAsyncLifetime
{
    private IHost _host = null!;
    private EventModelDescriptor _model = null!;

    public async ValueTask InitializeAsync()
    {
        _host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "workshops";
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "event_model_implied_tags";
                        m.DisableNpgsqlLogging = true;

                        m.Events.RegisterTagType<WorkshopId>("workshop").ForAggregate<SeatAllocation>();
                        m.Events.RegisterTagType<AttendeeId>("attendee").ForAggregate<SeatAllocation>();
                        // Typed rules. StoreOptions.Events is IEventStoreOptions, which doesn't declare the typed
                        // overload yet (marten#6239); the EventGraph behind it is the EventRegistry that does
                        var registry = (EventRegistry)m.Events;
                        registry.TagWith<AttendeeRegistered, AttendeeId>(e => new AttendeeId(e.Attendee));
                        registry.TagWith<SeatReserved, AttendeeId>(e => new AttendeeId(e.Attendee));

                        // Untyped on purpose: nothing outside the delegate says which tag type it returns
                        m.Events.TagWith<AttendeeCheckedIn>(e => new AttendeeId(e.Attendee));

                        m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(ReserveSeatHandler))
                    .IncludeType(typeof(CheckInAttendeeHandler))
                    .IncludeType(typeof(BookRoomHandler));
            }).Build();

        // Not started: resolving the code file collections compiles the handler graph, as the commands do
        _ = _host.Services.GetServices<ICodeFileCollection>().ToArray();

        _model = await WolverineEventModelExport.AssembleAsync(_host.Services, token: TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        _host.Dispose();
        return ValueTask.CompletedTask;
    }

    private EventModelSliceDescriptor slice(string name) => _model.Slices.Single(x => x.Name == name);

    [Fact]
    public void the_tag_catalogue_includes_the_tag_type_discovered_from_a_projection_identity()
    {
        _model.Tags.Select(x => x.Name).ShouldBe(["workshopId", "attendeeId", "roomId"], ignoreOrder: true);
    }

    [Fact]
    public void an_event_tagged_by_a_dcb_tag_member_and_a_typed_rule_reports_both_tags()
    {
        var s = slice(nameof(ReserveSeat));
        s.EmittedEvents.Select(x => x.Name).ShouldBe([nameof(SeatReserved)]);

        // [DcbTag] on Workshop, then the attendee tag from TagWith<SeatReserved, AttendeeId>
        s.TagsFor(s.EmittedEvents[0]).ShouldBe(["workshopId", "attendeeId"]);
    }

    [Fact]
    public void an_untyped_rule_s_tag_is_still_left_out()
    {
        var s = slice(nameof(CheckInAttendee));
        s.EmittedEvents.Select(x => x.Name).ShouldBe([nameof(AttendeeCheckedIn)]);

        // TagWith<AttendeeCheckedIn>(...) returns object, so the model can't say which tag it adds
        s.TagsFor(s.EmittedEvents[0]).ShouldBeEmpty();
    }

    [Fact]
    public void the_boundary_reads_include_the_rule_tagged_term()
    {
        slice(nameof(ReserveSeat)).Reads.Select(x => (x.Tag, x.Member)).ShouldBe(
        [
            ("workshopId", nameof(ReserveSeat.Workshop)),
            ("attendeeId", nameof(ReserveSeat.Attendee))
        ]);
    }

    [Fact]
    public void an_event_tagged_by_a_discovered_tag_type_reports_that_tag()
    {
        var s = slice(nameof(BookRoom));
        s.TagsFor(s.EmittedEvents.Single()).ShouldBe(["roomId"]);
        s.Reads.Select(x => (x.Tag, x.Member)).ShouldBe([("roomId", nameof(BookRoom.Room))]);
    }

    [Fact]
    public void describe_event_model_prints_the_implied_tags()
    {
        var text = EventModelReport.Plain(_model).ReplaceLineEndings("\n");

        text.ShouldContain("tags: SeatReserved [workshopId, attendeeId]");
        text.ShouldNotContain("tags: AttendeeCheckedIn");
        text.ShouldContain("tags: RoomBooked [roomId]");
    }
}
