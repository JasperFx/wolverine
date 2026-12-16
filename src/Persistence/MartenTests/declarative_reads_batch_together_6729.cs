using IntegrationTests;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Marten;
using MartenTests.Dcb.ImpliedTags;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace MartenTests;

/// <summary>
///     GH-6729. Every declarative read Marten can batch -- <c>[FirstOrDefault]</c>, <c>[All]</c>, <c>[Entity]</c>, a DCB
///     boundary, and so on -- resolves in ONE <c>IBatchedQuery</c> when a handler has more than one. These assert on the
///     generated source as well as on the data, since the batched and unbatched forms return the same thing.
/// </summary>
public class declarative_reads_batch_together_6729 : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private IHost _host = null!;

    public declarative_reads_batch_together_6729(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(Gh6729AvailabilityHandler))
                    .IncludeType(typeof(Gh6729CheckOutHandler))
                    .IncludeType(typeof(Gh6729BookRoomUnderPolicyHandler))
                    .IncludeType(typeof(Gh6729BookDeskRoomHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "gh6729_batching";

                    // RoomId is discovered as a DCB tag type from this projection's identity
                    m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
                }).IntegrateWithWolverine().UseLightweightSessions();
            }).StartAsync(TestContext.Current.CancellationToken);

        var store = _host.DocumentStore();
        await store.Storage.ApplyAllConfiguredChangesToDatabaseAsync();
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Gh6729Window));
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Gh6729Horizon));
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Gh6729Folio));
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Gh6729BookingPolicy));
        await store.Advanced.Clean.DeleteDocumentsByTypeAsync(typeof(Gh6729FrontDesk));

        await store.BulkInsertDocumentsAsync([new Gh6729Window { Week = 7, CurrentRoom = "101" }],
            cancellation: TestContext.Current.CancellationToken);
        await store.BulkInsertDocumentsAsync(
            [new Gh6729Horizon { Id = "101", SeededThrough = 5 }, new Gh6729Horizon { Id = "102", SeededThrough = 9 }],
            cancellation: TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private string sourceFor<T>()
    {
        _host.GetRuntime().Handlers.HandlerFor<T>();
        var chain = _host.GetRuntime().Handlers.ChainFor<T>().ShouldNotBeNull();
        var code = chain.SourceCode.ShouldNotBeNull();
        _output.WriteLine(code);
        return code;
    }

    private static void shouldBeOneBatch(string code)
    {
        code.Split("CreateBatchQuery()").Length.ShouldBe(2, "exactly one batched query");
        code.ShouldContain(".Execute(");
    }

    private Task<T> invoke<T>(object message)
        => _host.MessageBus().InvokeAsync<T>(message, TestContext.Current.CancellationToken);

    [Fact]
    public async Task first_or_default_and_all_share_one_batch()
    {
        var code = sourceFor<Gh6729ExtendWindow>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Query<MartenTests.Gh6729Window>().FirstOrDefault();");
        code.ShouldContain(".Query<MartenTests.Gh6729Horizon>().ToList();");
        code.ShouldNotContain("FirstOrDefaultAsync");
        code.ShouldNotContain("ToListAsync");

        var rolled = await invoke<Gh6729WindowRolled>(new Gh6729ExtendWindow());
        rolled.ShouldBe(new Gh6729WindowRolled(7, 2));
    }

    [Fact]
    public async Task first_or_default_and_an_entity_share_one_batch()
    {
        var code = sourceFor<Gh6729AddRoom>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Query<MartenTests.Gh6729Window>().FirstOrDefault();");
        code.ShouldContain(".Load<MartenTests.Gh6729Horizon>(");
        code.ShouldNotContain("LoadAsync");

        (await invoke<Gh6729RoomRead>(new Gh6729AddRoom("102"))).ShouldBe(new Gh6729RoomRead(7, 9));
        (await invoke<Gh6729RoomRead>(new Gh6729AddRoom("999"))).ShouldBe(new Gh6729RoomRead(7, null));
    }

    [Fact]
    public async Task a_required_entity_first_or_default_and_all_share_one_batch()
    {
        var code = sourceFor<Gh6729RequireRoom>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Query<MartenTests.Gh6729Window>().FirstOrDefault();");
        code.ShouldContain(".Load<MartenTests.Gh6729Horizon>(");
        code.ShouldContain(".Query<MartenTests.Gh6729Folio>().ToList();");

        (await invoke<Gh6729RoomRead>(new Gh6729RequireRoom("101"))).ShouldBe(new Gh6729RoomRead(7, 5));
    }

    [Fact]
    public async Task a_lone_first_or_default_is_left_standalone()
    {
        var code = sourceFor<Gh6729ReadWindow>();

        code.ShouldNotContain("CreateBatchQuery()");
        code.ShouldContain("FirstOrDefaultAsync");

        (await invoke<Gh6729WindowRolled>(new Gh6729ReadWindow())).ShouldBe(new Gh6729WindowRolled(7, 0));
    }

    [Fact]
    public async Task an_entity_keyed_by_what_a_batched_read_returns_stays_out_of_the_batch()
    {
        // The [Entity] id comes from CurrentRoom(window), and window is a [FirstOrDefault] read: batching the load with
        // it would make the batch wait on its own result
        var code = sourceFor<Gh6729RollCurrentRoom>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Query<MartenTests.Gh6729Window>().FirstOrDefault();");
        code.ShouldContain(".Query<MartenTests.Gh6729Folio>().ToList();");
        code.ShouldContain("LoadAsync<MartenTests.Gh6729Horizon>(");
        code.ShouldNotContain(".Load<MartenTests.Gh6729Horizon>(");

        (await invoke<Gh6729RoomRead>(new Gh6729RollCurrentRoom())).ShouldBe(new Gh6729RoomRead(7, 5));
    }

    [Fact]
    public async Task an_entity_loads_by_the_value_a_strong_typed_id_wraps()
    {
        var folio = new Gh6729Folio { Id = Guid.NewGuid(), Balance = 125 };
        await _host.DocumentStore().BulkInsertDocumentsAsync([folio], cancellation: TestContext.Current.CancellationToken);

        var code = sourceFor<Gh6729CheckOut>();

        code.ShouldContain(".BookingId.Value");
        shouldBeOneBatch(code);
        code.ShouldContain(".Load<MartenTests.Gh6729Folio>(");

        (await invoke<Gh6729CheckedOut>(new Gh6729CheckOut(new Gh6729BookingId(folio.Id))))
            .ShouldBe(new Gh6729CheckedOut(125, 7));
        (await invoke<Gh6729CheckedOut>(new Gh6729CheckOut(new Gh6729BookingId(Guid.NewGuid()))))
            .ShouldBe(new Gh6729CheckedOut(null, 7));
    }

    [Fact]
    public async Task a_dcb_boundary_joins_the_batch()
    {
        await _host.DocumentStore().BulkInsertDocumentsAsync([new Gh6729BookingPolicy { MaximumTitleLength = 20 }],
            cancellation: TestContext.Current.CancellationToken);

        var room = new RoomId(Guid.NewGuid());
        await using (var session = _host.DocumentStore().LightweightSession())
        {
            session.Events.Append(Guid.NewGuid(), new RoomOpened(room, 2));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var code = sourceFor<Gh6729BookRoomUnderPolicy>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Events.FetchForWritingByTags<MartenTests.Dcb.ImpliedTags.RoomAvailability>(");
        code.ShouldContain(".Query<MartenTests.Gh6729BookingPolicy>().FirstOrDefault();");

        await _host.InvokeMessageAndWaitAsync(new Gh6729BookRoomUnderPolicy(room, "A very long session title"));

        await using var query = _host.DocumentStore().QuerySession();
        var booked = await query.Events.QueryByTagsAsync(EventTagQuery.For(room).AndEventsOfType<RoomBooked>(),
            TestContext.Current.CancellationToken);
        booked.Single().Data.ShouldBe(new RoomBooked(room, "A very long session "));
    }

    [Fact]
    public async Task a_dcb_boundary_whose_tag_query_needs_a_batched_read_stays_out_of_the_batch()
    {
        var room = new RoomId(Guid.NewGuid());
        await using (var session = _host.DocumentStore().LightweightSession())
        {
            session.Store(new Gh6729FrontDesk { Room = room });
            session.Events.Append(Guid.NewGuid(), new RoomOpened(room, 2));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var code = sourceFor<Gh6729BookDeskRoom>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Query<MartenTests.Gh6729FrontDesk>().FirstOrDefault();");
        code.ShouldContain(".Query<MartenTests.Gh6729Horizon>().ToList();");
        code.ShouldContain("session.Events.FetchForWritingByTags<MartenTests.Dcb.ImpliedTags.RoomAvailability>(");
        code.ShouldNotContain(".Events.FetchForWritingByTags<MartenTests.Dcb.ImpliedTags.RoomAvailability>(eventTagQuery);");

        await _host.InvokeMessageAndWaitAsync(new Gh6729BookDeskRoom("Desk session"));

        await using var query = _host.DocumentStore().QuerySession();
        var booked = await query.Events.QueryByTagsAsync(EventTagQuery.For(room).AndEventsOfType<RoomBooked>(),
            TestContext.Current.CancellationToken);
        booked.Single().Data.ShouldBe(new RoomBooked(room, "Desk session"));
    }
}

/// <summary>
///     GH-6729. A strong-typed id that does not wrap the document's identity type is a codegen error that names the
///     mismatch, rather than "unable to determine a value variable named".
/// </summary>
public class entity_with_a_mismatched_strong_typed_id_6729
{
    [Fact]
    public async Task the_error_names_the_type_mismatch()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6729CheckOutByCodeHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "gh6729_batching";
                }).IntegrateWithWolverine().UseLightweightSessions();
            }).StartAsync(TestContext.Current.CancellationToken);

        var ex = Should.Throw<Exception>(() => host.GetRuntime().Handlers.HandlerFor<Gh6729CheckOutByCode>());

        var message = ex.ToString();
        message.ShouldContain("InvalidEntityLoadUsageException");
        message.ShouldContain("Gh6729CheckOutByCode has a member 'BookingId', but it is a Gh6729ShortCode");
        message.ShouldContain("Gh6729Folio is identified by a Guid");

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public class Gh6729Window
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Week { get; set; }
    public string CurrentRoom { get; set; } = "";
}

public class Gh6729Horizon
{
    public string Id { get; set; } = null!;
    public int SeededThrough { get; set; }
}

public class Gh6729Folio
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }
}

public class Gh6729BookingPolicy
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int MaximumTitleLength { get; set; }
}

public class Gh6729FrontDesk
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public RoomId Room { get; set; }
}

public readonly record struct Gh6729BookingId(Guid Value);

public readonly record struct Gh6729ShortCode(string Value);

public record Gh6729ExtendWindow;
public record Gh6729ReadWindow;
public record Gh6729AddRoom(string RoomNumber);
public record Gh6729RequireRoom(string RoomNumber);
public record Gh6729RollCurrentRoom;
public record Gh6729WindowRolled(int? Week, int Horizons);
public record Gh6729RoomRead(int? Week, int? SeededThrough);

public record Gh6729CheckOut(Gh6729BookingId BookingId);
public record Gh6729CheckedOut(decimal? Balance, int? Week);
public record Gh6729CheckOutByCode(Gh6729ShortCode BookingId);

public record Gh6729BookRoomUnderPolicy(RoomId Room, string Title);
public record Gh6729BookDeskRoom(string Title);

[WolverineIgnore]
public static class Gh6729AvailabilityHandler
{
    // The shape of the HotelManagement rehearsal's AvailabilityMaintainer (GH-6729)
    public static Gh6729WindowRolled Handle(Gh6729ExtendWindow _, [FirstOrDefault] Gh6729Window? window,
        [All] IReadOnlyList<Gh6729Horizon> horizons)
        => new(window?.Week, horizons.Count);

    public static Gh6729RoomRead Handle(Gh6729AddRoom added, [FirstOrDefault] Gh6729Window? window,
        [Entity(nameof(Gh6729AddRoom.RoomNumber))] Gh6729Horizon? horizon)
        => new(window?.Week, horizon?.SeededThrough);

    public static Gh6729RoomRead Handle(Gh6729RequireRoom required, [FirstOrDefault] Gh6729Window? window,
        [Entity(nameof(Gh6729RequireRoom.RoomNumber))] Gh6729Horizon horizon, [All] IReadOnlyList<Gh6729Folio> folios)
        => new(window?.Week, horizon.SeededThrough);

    public static Gh6729WindowRolled Handle(Gh6729ReadWindow _, [FirstOrDefault] Gh6729Window? window)
        => new(window?.Week, 0);

    // The [Entity] below is keyed by this, which takes the [FirstOrDefault] window
    public static string CurrentRoom(Gh6729Window? window) => window?.CurrentRoom ?? "";

    public static Gh6729RoomRead Handle(Gh6729RollCurrentRoom _, [FirstOrDefault] Gh6729Window? window,
        [All] IReadOnlyList<Gh6729Folio> folios,
        [Entity("CurrentRoom", ValueSource = ValueSource.Method)] Gh6729Horizon? horizon)
        => new(window?.Week, horizon?.SeededThrough);
}

[WolverineIgnore]
public static class Gh6729CheckOutHandler
{
    // BookingId is a strong-typed id, and Gh6729Folio.Id a Guid: the load is by BookingId.Value
    public static Gh6729CheckedOut Handle(Gh6729CheckOut command,
        [Entity(nameof(Gh6729CheckOut.BookingId))] Gh6729Folio? folio, [FirstOrDefault] Gh6729Window? window)
        => new(folio?.Balance, window?.Week);
}

[WolverineIgnore]
public static class Gh6729CheckOutByCodeHandler
{
    // A strong-typed id wrapping a string cannot load a Guid-keyed document
    public static Gh6729CheckedOut Handle(Gh6729CheckOutByCode command,
        [Entity(nameof(Gh6729CheckOutByCode.BookingId))] Gh6729Folio? folio)
        => new(folio?.Balance, null);
}

[WolverineIgnore]
public static class Gh6729BookRoomUnderPolicyHandler
{
    public static EventTagQuery Load(Gh6729BookRoomUnderPolicy command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    public static RoomBooked Handle(Gh6729BookRoomUnderPolicy command, [DcbModel] RoomAvailability? room,
        [FirstOrDefault] Gh6729BookingPolicy? policy)
    {
        if (room is null || room.Booked >= room.Sessions) throw new InvalidOperationException("No free session");

        var title = policy is null || command.Title.Length <= policy.MaximumTitleLength
            ? command.Title
            : command.Title[..policy.MaximumTitleLength];

        return new RoomBooked(command.Room, title);
    }
}

[WolverineIgnore]
public static class Gh6729BookDeskRoomHandler
{
    // The tag query is built from the [FirstOrDefault] desk, so the boundary has to wait for it
    public static EventTagQuery Load(Gh6729BookDeskRoom command, Gh6729FrontDesk? desk)
        => EventTagQuery.For(desk!.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    public static RoomBooked Handle(Gh6729BookDeskRoom command, [FirstOrDefault] Gh6729FrontDesk? desk,
        [All] IReadOnlyList<Gh6729Horizon> horizons, [DcbModel] RoomAvailability? room)
        => room is not null && room.Booked < room.Sessions
            ? new RoomBooked(desk!.Room, command.Title)
            : throw new InvalidOperationException("No free session");
}
