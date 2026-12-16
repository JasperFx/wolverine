using IntegrationTests;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Polecat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PolecatTests.Dcb.ImpliedTags;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Polecat;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace PolecatTests;

/// <summary>
///     GH-6729. The Polecat port of MartenTests.declarative_reads_batch_together_6729: every declarative read Polecat
///     can batch resolves in ONE batched query when a handler has more than one. Asserts on the generated source as well
///     as on the data, since the batched and unbatched forms return the same thing.
/// </summary>
public class declarative_reads_batch_together_6729 : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;

    private IHost _host = null!;

    public declarative_reads_batch_together_6729(ITestOutputHelper output) => _output = output;

    public async ValueTask InitializeAsync()
    {

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(Pc6729Handler))
                    .IncludeType(typeof(Pc6729BookRoomUnderPolicyHandler))
                    .IncludeType(typeof(Pc6729BookDeskRoomHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddPolecat(m =>
                {
                    m.ConnectionString = Servers.SqlServerConnectionString;
                    m.DatabaseSchemaName = "pc_gh6729_batching";

                    // RoomId is discovered as a DCB tag type from this projection's identity
                    m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
                }).UseLightweightSessions().IntegrateWithWolverine();
            }).StartAsync(TestContext.Current.CancellationToken);

        var store = (DocumentStore)theStore;
        await store.Database.ApplyAllConfiguredChangesToDatabaseAsync();
        await store.Advanced.Clean.DeleteAllDocumentsAsync();

        await using var session = theStore.LightweightSession();
        session.Store(new Pc6729Window { Week = 7, CurrentRoom = "101" });
        session.Store(new Pc6729Horizon { Id = "101", SeededThrough = 5 });
        session.Store(new Pc6729Horizon { Id = "102", SeededThrough = 9 });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();

    }

    private IDocumentStore theStore => _host.Services.GetRequiredService<IDocumentStore>();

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
        var code = sourceFor<Pc6729ExtendWindow>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Query<PolecatTests.Pc6729Window>().FirstOrDefault();");
        code.ShouldNotContain("FirstOrDefaultAsync");
        code.ShouldNotContain("ToListAsync");

        (await invoke<Pc6729WindowRolled>(new Pc6729ExtendWindow())).ShouldBe(new Pc6729WindowRolled(7, 2));
    }

    [Fact]
    public async Task first_or_default_and_an_entity_share_one_batch()
    {
        var code = sourceFor<Pc6729AddRoom>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Query<PolecatTests.Pc6729Window>().FirstOrDefault();");
        code.ShouldContain(".Load<PolecatTests.Pc6729Horizon>(");
        code.ShouldNotContain("LoadAsync");

        (await invoke<Pc6729RoomRead>(new Pc6729AddRoom("102"))).ShouldBe(new Pc6729RoomRead(7, 9));
        (await invoke<Pc6729RoomRead>(new Pc6729AddRoom("999"))).ShouldBe(new Pc6729RoomRead(7, null));
    }

    [Fact]
    public async Task a_lone_first_or_default_is_left_standalone()
    {
        var code = sourceFor<Pc6729ReadWindow>();

        code.ShouldNotContain("CreateBatchQuery()");
        code.ShouldContain("FirstOrDefaultAsync");

        (await invoke<Pc6729WindowRolled>(new Pc6729ReadWindow())).ShouldBe(new Pc6729WindowRolled(7, 0));
    }

    [Fact]
    public async Task an_entity_loads_by_the_value_a_strong_typed_id_wraps_in_the_batch()
    {
        var folio = new Pc6729Folio { Id = Guid.NewGuid(), Balance = 125 };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(folio);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var code = sourceFor<Pc6729CheckOut>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Load<PolecatTests.Pc6729Folio>(");
        code.ShouldContain(".BookingId.Value");

        (await invoke<Pc6729CheckedOut>(new Pc6729CheckOut(new Pc6729BookingId(folio.Id))))
            .ShouldBe(new Pc6729CheckedOut(125, 7));
        (await invoke<Pc6729CheckedOut>(new Pc6729CheckOut(new Pc6729BookingId(Guid.NewGuid()))))
            .ShouldBe(new Pc6729CheckedOut(null, 7));
    }

    [Fact]
    public async Task a_dcb_boundary_joins_the_batch()
    {
        var room = new RoomId(Guid.NewGuid());
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new Pc6729BookingPolicy { MaximumTitleLength = 20 });
            session.Events.Append(Guid.NewGuid(), new RoomOpened(room, 2));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var code = sourceFor<Pc6729BookRoomUnderPolicy>();

        shouldBeOneBatch(code);
        code.ShouldContain(".FetchForWritingByTags<PolecatTests.Dcb.ImpliedTags.RoomAvailability>(eventTagQuery);");

        await _host.InvokeMessageAndWaitAsync(new Pc6729BookRoomUnderPolicy(room, "A very long session title"));

        await using var query = theStore.QuerySession();
        var booked = await query.Events.QueryByTagsAsync(EventTagQuery.For(room).AndEventsOfType<RoomBooked>(),
            TestContext.Current.CancellationToken);
        booked.Single().Data.ShouldBe(new RoomBooked(room, "A very long session "));
    }

    [Fact]
    public async Task a_dcb_boundary_whose_tag_query_needs_a_batched_read_stays_out_of_the_batch()
    {
        var room = new RoomId(Guid.NewGuid());
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new Pc6729FrontDesk { Room = room });
            session.Events.Append(Guid.NewGuid(), new RoomOpened(room, 2));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var code = sourceFor<Pc6729BookDeskRoom>();

        shouldBeOneBatch(code);
        code.ShouldNotContain(".FetchForWritingByTags<PolecatTests.Dcb.ImpliedTags.RoomAvailability>(eventTagQuery);");
        code.ShouldContain(".Events.FetchForWritingByTags<PolecatTests.Dcb.ImpliedTags.RoomAvailability>(eventTagQuery, ");

        await _host.InvokeMessageAndWaitAsync(new Pc6729BookDeskRoom("Desk session"));

        await using var query = theStore.QuerySession();
        var booked = await query.Events.QueryByTagsAsync(EventTagQuery.For(room).AndEventsOfType<RoomBooked>(),
            TestContext.Current.CancellationToken);
        booked.Single().Data.ShouldBe(new RoomBooked(room, "Desk session"));
    }
}

public class Pc6729Window
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Week { get; set; }
    public string CurrentRoom { get; set; } = "";
}

public class Pc6729Horizon
{
    public string Id { get; set; } = null!;
    public int SeededThrough { get; set; }
}

public class Pc6729Folio
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }
}

public class Pc6729BookingPolicy
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int MaximumTitleLength { get; set; }
}

public class Pc6729FrontDesk
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public RoomId Room { get; set; }
}

public readonly record struct Pc6729BookingId(Guid Value);

public record Pc6729ExtendWindow;
public record Pc6729ReadWindow;
public record Pc6729AddRoom(string RoomNumber);
public record Pc6729WindowRolled(int? Week, int Horizons);
public record Pc6729RoomRead(int? Week, int? SeededThrough);
public record Pc6729CheckOut(Pc6729BookingId BookingId);
public record Pc6729CheckedOut(decimal? Balance, int? Week);
public record Pc6729BookRoomUnderPolicy(RoomId Room, string Title);
public record Pc6729BookDeskRoom(string Title);

[WolverineIgnore]
public static class Pc6729Handler
{
    public static Pc6729WindowRolled Handle(Pc6729ExtendWindow _, [FirstOrDefault] Pc6729Window? window,
        [All] IReadOnlyList<Pc6729Horizon> horizons)
        => new(window?.Week, horizons.Count);

    public static Pc6729RoomRead Handle(Pc6729AddRoom added, [FirstOrDefault] Pc6729Window? window,
        [Entity(nameof(Pc6729AddRoom.RoomNumber))] Pc6729Horizon? horizon)
        => new(window?.Week, horizon?.SeededThrough);

    public static Pc6729WindowRolled Handle(Pc6729ReadWindow _, [FirstOrDefault] Pc6729Window? window)
        => new(window?.Week, 0);

    public static Pc6729CheckedOut Handle(Pc6729CheckOut command,
        [Entity(nameof(Pc6729CheckOut.BookingId))] Pc6729Folio? folio, [FirstOrDefault] Pc6729Window? window)
        => new(folio?.Balance, window?.Week);
}

[WolverineIgnore]
public static class Pc6729BookRoomUnderPolicyHandler
{
    public static EventTagQuery Load(Pc6729BookRoomUnderPolicy command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    public static RoomBooked Handle(Pc6729BookRoomUnderPolicy command, [DcbModel] RoomAvailability? room,
        [FirstOrDefault] Pc6729BookingPolicy? policy)
    {
        if (room is null || room.Booked >= room.Sessions) throw new InvalidOperationException("No free session");

        var title = policy is null || command.Title.Length <= policy.MaximumTitleLength
            ? command.Title
            : command.Title[..policy.MaximumTitleLength];

        return new RoomBooked(command.Room, title);
    }
}

[WolverineIgnore]
public static class Pc6729BookDeskRoomHandler
{
    // The tag query is built from the [FirstOrDefault] desk, so the boundary has to wait for it
    public static EventTagQuery Load(Pc6729BookDeskRoom command, Pc6729FrontDesk? desk)
        => EventTagQuery.For(desk!.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    public static RoomBooked Handle(Pc6729BookDeskRoom command, [FirstOrDefault] Pc6729FrontDesk? desk,
        [All] IReadOnlyList<Pc6729Horizon> horizons, [DcbModel] RoomAvailability? room)
        => room is not null && room.Booked < room.Sessions
            ? new RoomBooked(desk!.Room, command.Title)
            : throw new InvalidOperationException("No free session");
}
