using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Events.EventModeling;
using Marten;
using MartenTests.Dcb.Hotel6372;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.Marten;

namespace MartenTests.Dcb.Hotel6728;

// GH-6728 (jasperfx#1445), against a Marten-backed host in the shape of the HotelManagement sample's Book Room: the derived
// model names the events the [DcbModel] IEventBoundary<BookingDecision> folds on each of its boundary reads, and a
// declared .ByTag<...>(...).Of<...>() is compared with them. The host is built and never started, as the
// describe-event-model command builds it.
public abstract class describe_event_model_dcb_boundary_events_6728_context : IAsyncLifetime
{
    private IHost _host = null!;
    protected EventModelDescriptor Model { get; private set; } = null!;

    protected abstract string Schema { get; }

    // The Book Room slice as the application's model declares it
    protected abstract void Declare(EventModelBuilder model);

    public async ValueTask InitializeAsync()
    {
        _host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "hotel6728";
                opts.AutoRegisterEventModelDefinitions = false;

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = Schema;
                        m.DisableNpgsqlLogging = true;

                        m.Events.RegisterTagType<RoomNumber>("room").ForAggregate<BookingDecision>();
                        m.Events.RegisterTagType<GuestEmail>("email").ForAggregate<BookingDecision>();

                        m.Events.TagWith<RoomAdded, RoomNumber>(e => new RoomNumber(e.RoomNumber));
                        m.Events.TagWith<Registered, GuestEmail>(e => new GuestEmail(e.Email));
                        m.Events.TagWith<RoomBooked, RoomNumber>(e => new RoomNumber(e.RoomNumber));
                        m.Events.TagWith<CheckedOut, RoomNumber>(e => new RoomNumber(e.RoomNumber));
                        m.Events.TagWith<CheckedOut, GuestEmail>(e => new GuestEmail(e.Email));
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();

                opts.Services.AddEventModel("hotel6728", Declare);

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(AddRoomHandler))
                    .IncludeType(typeof(RegisterHandler))
                    .IncludeType(typeof(CheckOutHandler))
                    .IncludeType(typeof(BookRoomHandler));
            }).Build();

        // Not started: resolving the code file collections compiles the handler graph, as the commands do
        _ = _host.Services.GetServices<ICodeFileCollection>().ToArray();

        Model = await WolverineEventModelExport.AssembleAsync(_host.Services, token: TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        _host.Dispose();
        return ValueTask.CompletedTask;
    }

    protected EventModelSliceDescriptor BookRoomSlice => Model.Slices.Single(x => x.Name == nameof(BookRoom));
}

// The boundary the sample's Load builds: the room's addition, bookings and checkouts by the room, the registration by the
// guest. BookingDecision folds exactly those. BookRoom carries plain values rather than tag types, so the code reads each
// tag the registry binds to BookingDecision (ForAggregate) with no command member, and the declaration says the same
// with ByTag<TTag>()
public class describe_event_model_dcb_boundary_events_6728 : describe_event_model_dcb_boundary_events_6728_context
{
    protected override string Schema => "describe_event_model_6728";

    protected override void Declare(EventModelBuilder model)
        => model.Command<BookRoom>()
            .Decides<BookingDecision>()
            .ByTag<RoomNumber>().Of<RoomAdded, RoomBooked, CheckedOut>()
            .ByTag<GuestEmail>().Of<Registered>()
            .Emits<RoomBooked>();

    [Fact]
    public void each_boundary_read_carries_what_the_boundary_model_folds()
    {
        var reads = BookRoomSlice.Reads;
        reads.Select(x => x.Tag).ShouldBe(["roomNumber", "guestEmail"]);

        foreach (var read in reads)
        {
            read.DerivedEventTypes!.Select(x => x.Name).ShouldBe([nameof(RoomAdded), nameof(Registered), nameof(RoomBooked), nameof(CheckedOut)]);
            read.DerivedEventTypesUnknown.ShouldBeFalse();
        }

        // ...beside the declared narrowing
        reads[0].EventTypes.Select(x => x.Name).ShouldBe([nameof(RoomAdded), nameof(RoomBooked), nameof(CheckedOut)]);
        reads[1].EventTypes.Select(x => x.Name).ShouldBe([nameof(Registered)]);
    }

    [Fact]
    public void a_declaration_the_code_agrees_with_raises_no_hotspot()
    {
        BookRoomSlice.BoundaryDisagreements.ShouldBeEmpty();

        var text = EventModelReport.Plain(Model).ReplaceLineEndings("\n");
        text.ShouldContain("boundary reads: BookingDecision (model) reads [RoomAdded, RoomBooked, CheckedOut] by roomNumber; " +
                           "BookingDecision (model) reads [Registered] by guestEmail");
        text.ShouldNotContain("Boundary of BookingDecision");

        // The reads agree too: the command carries plain values, so both sides read each tag the registry binds to
        // BookingDecision, with no command member
        BookRoomSlice.Hotspots.ShouldNotContain(x => x.Role == EventModelRole.Reads);
    }
}

// The same code against a declaration that leaves the checkouts out
public class describe_event_model_dcb_boundary_disagreement_6728 : describe_event_model_dcb_boundary_events_6728_context
{
    protected override string Schema => "describe_event_model_6728_disagree";

    protected override void Declare(EventModelBuilder model)
        => model.Command<BookRoom>()
            .Decides<BookingDecision>()
            .ByTag<RoomNumber>().Of<RoomAdded, RoomBooked>()
            .ByTag<GuestEmail>().Of<Registered>()
            .Emits<RoomBooked>();

    [Fact]
    public void the_boundary_disagreement_is_on_the_slice()
    {
        var hotspot = BookRoomSlice.BoundaryDisagreements.ShouldHaveSingleItem();
        hotspot.BoundaryReadType.ShouldBe(nameof(BookingDecision));
        hotspot.Text.ShouldBe("Boundary of BookingDecision by roomNumber, guestEmail: the code reads CheckedOut, which the declaration " +
                              "does not name. Correct the .Of<…>() or the events the code folds");
    }

    [Fact]
    public void describe_event_model_prints_it_under_the_slice()
    {
        var text = EventModelReport.Plain(Model).ReplaceLineEndings("\n");
        text.ShouldContain("SourceDisagreement: Boundary of BookingDecision by roomNumber, guestEmail: the code reads CheckedOut");

        EventModelReport.Plain(Model, new EventModelReportFilter(HotspotsOnly: true)).ShouldContain(nameof(BookRoom));
    }

    [Fact]
    public void the_export_carries_it()
    {
        var json = WolverineEventModelExport.ToJson(Model);
        json.ShouldContain("\"boundaryDisagreements\"");
        json.ShouldContain("the code reads CheckedOut, which the declaration does not name");
        json.ShouldContain("\"derivedEventTypes\"");
    }
}
