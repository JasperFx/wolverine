using IntegrationTests;
using JasperFx.CodeGeneration;
using JasperFx.Events;
using JasperFx.Events.EventModeling;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using Marten.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.Marten;
using Wolverine.Persistence.EventSourcing;

namespace MartenTests.Dcb.Hotel6372;

// GH-6372, against a Marten-backed host in the shape of the HotelManagement sample: events keep plain values and
// typed tag rules tag them, Book Room decides against [DcbModel] IEventBoundary<BookingDecision>, and the read
// models are a multi-stream projection and a batch IProjection. The host is built and never started, as the
// describe-event-model command builds it.
public class describe_event_model_dcb_6372 : IAsyncLifetime
{
    private IHost _host = null!;
    private EventModelDescriptor _model = null!;

    public async ValueTask InitializeAsync()
    {
        _host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "hotel6372";
                opts.AutoRegisterEventModelDefinitions = false;

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "describe_event_model_6372";
                        m.DisableNpgsqlLogging = true;

                        m.Events.RegisterTagType<RoomNumber>("room").ForAggregate<BookingDecision>();
                        m.Events.RegisterTagType<GuestEmail>("email").ForAggregate<BookingDecision>();

                        m.Events.TagWith<RoomAdded, RoomNumber>(e => new RoomNumber(e.RoomNumber));
                        m.Events.TagWith<Registered, GuestEmail>(e => new GuestEmail(e.Email));
                        m.Events.TagWith<RoomBooked, RoomNumber>(e => new RoomNumber(e.RoomNumber));
                        m.Events.TagWith<CheckedOut, RoomNumber>(e => new RoomNumber(e.RoomNumber));
                        m.Events.TagWith<CheckedOut, GuestEmail>(e => new GuestEmail(e.Email));

                        m.Projections.Add<BookingLookupProjection>(ProjectionLifecycle.Inline);
                        m.Projections.Add(new RoomAvailabilityProjection(), ProjectionLifecycle.Inline, nameof(RoomAvailability));
                        m.Schema.For<RoomAvailability>();
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine();

                // The declared views, as the sample's model declares them
                opts.Services.AddEventModel("hotel6372", model =>
                {
                    model.View<BookingLookup>().From<RoomBooked>();
                    model.View<RoomAvailability>().From<RoomBooked>().From<CheckedOut>();
                });

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(AddRoomHandler))
                    .IncludeType(typeof(RegisterHandler))
                    .IncludeType(typeof(CheckOutHandler))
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
    public void book_room_decides_against_the_boundary_model_not_the_boundary()
    {
        slice(nameof(BookRoom)).AggregateTypes.Select(x => x.Name).ShouldBe([nameof(BookingDecision)]);

        var aggregate = _model.Aggregates.Single(x => x.Type.Name == nameof(BookingDecision));
        aggregate.AppliedEvents.Select(x => x.Name).ShouldBe([nameof(RoomAdded), nameof(Registered), nameof(RoomBooked), nameof(CheckedOut)]);
    }

    [Fact]
    public void the_boundary_query_reads_each_tag_through_the_events_that_carry_it()
    {
        var query = EventModelBoundaryQueries.For(_model, slice(nameof(BookRoom)));

        query.Terms.Select(x => (x.Tag, string.Join(", ", x.EventTypes.Select(t => t.Name)))).ShouldBe(
        [
            ("roomNumber", "RoomBooked, RoomAdded, CheckedOut"),
            ("guestEmail", "Registered, CheckedOut")
        ]);
    }

    [Fact]
    public void a_multi_stream_projection_and_a_batch_projection_handle_their_views()
    {
        slice(nameof(BookingLookup)).ProjectionTypes.Select(x => x.Name).ShouldBe([nameof(BookingLookupProjection)]);
        slice(nameof(RoomAvailability)).ProjectionTypes.Select(x => x.Name).ShouldBe([nameof(RoomAvailabilityProjection)]);
    }

    [Fact]
    public void describe_event_model_prints_the_boundary_query_and_the_projections()
    {
        var text = EventModelReport.Plain(_model).ReplaceLineEndings("\n");

        text.ShouldContain("boundary query: roomNumber: RoomBooked, RoomAdded, CheckedOut; guestEmail: Registered, CheckedOut");
        text.ShouldNotContain("(no event types)");
        text.ShouldContain("handled by: BookingLookupProjection (projection)");
        text.ShouldContain("handled by: RoomAvailabilityProjection (projection)");
        text.ShouldNotContain("handled by: nothing yet");
    }
}

#region sample types for GH-6372

public record RoomNumber(int Value);
public record GuestEmail(string Value);

public record AddRoom(int RoomNumber);
public record Register(string Email);
public record CheckOut(Guid BookingId, int RoomNumber, string Email);
public record BookRoom(int RoomNumber, string Email);

public record RoomAdded(int RoomNumber);
public record Registered(string Email);
public record RoomBooked(Guid BookingId, int RoomNumber, string Email);
public record CheckedOut(Guid BookingId, int RoomNumber, string Email);

public class BookingDecision
{
    public bool RoomExists { get; private set; }
    public bool GuestRegistered { get; private set; }

    public void Apply(RoomAdded e) => RoomExists = true;
    public void Apply(Registered e) => GuestRegistered = true;
    public void Apply(RoomBooked e) { }
    public void Apply(CheckedOut e) { }
}

public static class AddRoomHandler
{
    [Emits(typeof(RoomAdded))]
    public static void Handle(AddRoom command) { }
}

public static class RegisterHandler
{
    [Emits(typeof(Registered))]
    public static void Handle(Register command) { }
}

public static class CheckOutHandler
{
    [Emits(typeof(CheckedOut))]
    public static void Handle(CheckOut command) { }
}

public static class BookRoomHandler
{
    public static EventTagQuery Load(BookRoom command)
        => EventTagQuery.For(new RoomNumber(command.RoomNumber)).AndEventsOfType<RoomAdded, RoomBooked, CheckedOut>()
            .Or(new GuestEmail(command.Email)).AndEventsOfType<Registered>();

    [Emits(typeof(RoomBooked))]
    public static void Handle(BookRoom command, [DcbModel] IEventBoundary<BookingDecision> boundary)
    {
        boundary.AppendOne(new RoomBooked(Guid.NewGuid(), command.RoomNumber, command.Email));
    }
}

public class BookingLookup
{
    public Guid Id { get; set; }
    public int RoomNumber { get; set; }
}

public class BookingLookupProjection : MultiStreamProjection<BookingLookup, Guid>
{
    public BookingLookupProjection() => Identity<RoomBooked>(e => e.BookingId);

    public void Apply(RoomBooked e, BookingLookup view) => view.RoomNumber = e.RoomNumber;
}

public class RoomAvailability
{
    public string Id { get; set; } = string.Empty;
    public bool Booked { get; set; }
}

// Works a batch of events at a time and names nothing it writes, so it is registered under its read model's name
public class RoomAvailabilityProjection : IProjection
{
    public Task ApplyAsync(IDocumentOperations operations, IReadOnlyList<IEvent> events, CancellationToken cancellation)
    {
        foreach (var booked in events.Select(x => x.Data).OfType<RoomBooked>())
        {
            operations.Store(new RoomAvailability { Id = booked.RoomNumber.ToString(), Booked = true });
        }

        return Task.CompletedTask;
    }
}

#endregion
