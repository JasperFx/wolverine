using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Projections;
using Polecat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.Polecat;

namespace PolecatTests.Dcb.ImpliedTags;

// GH-6207: describe-event-model over a Polecat host whose events are tagged implicitly. The tag catalogue includes
// the tag type Polecat discovered from a projection identity, and an event's [DcbTag] members are reported as its
// tags (GH-6189). The tag rules here are untyped (TagWith<TEvent>), delegates returning object, so the tag they add
// can't be derived from the code and is left out. Polecat's EventStoreOptions has no typed TagWith<TEvent, TTag>
// yet (polecat#1187); the Marten copy of this test shows a typed rule's tag reported (jasperfx#1356).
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
                opts.Services.AddPolecat(m =>
                    {
                        m.ConnectionString = Servers.SqlServerConnectionString;
                        m.DatabaseSchemaName = "event_model_implied_tags";

                        m.Events.RegisterTagType<WorkshopId>("workshop").ForAggregate<SeatAllocation>();
                        m.Events.RegisterTagType<AttendeeId>("attendee").ForAggregate<SeatAllocation>();
                        m.Events.TagWith<AttendeeRegistered>(e => new AttendeeId(e.Attendee));
                        m.Events.TagWith<SeatReserved>(e => new AttendeeId(e.Attendee));

                        m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(ReserveSeatHandler))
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
    public void an_event_tagged_by_a_dcb_tag_member_reports_that_tag()
    {
        var s = slice(nameof(ReserveSeat));
        s.EmittedEvents.Select(x => x.Name).ShouldBe([nameof(SeatReserved)]);

        // [DcbTag] on Workshop is derived; the attendee tag comes from a tag rule, which can't be read
        s.TagsFor(s.EmittedEvents[0]).ShouldBe(["workshopId"]);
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

        text.ShouldContain("tags: SeatReserved [workshopId]");
        text.ShouldContain("tags: RoomBooked [roomId]");
    }
}
