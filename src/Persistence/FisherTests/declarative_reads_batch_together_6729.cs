using IntegrationTests;
using JasperFx.Events.Projections;
using JasperFx.Events.Tags;
using Fisher;
using JasperFx;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using FisherTests.Dcb.ImpliedTags;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Fisher;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace FisherTests;

/// <summary>
///     GH-6729. The Fisher port of MartenTests.declarative_reads_batch_together_6729: every declarative read Fisher
///     can batch resolves in ONE batched query when a handler has more than one. Asserts on the generated source as well
///     as on the data, since the batched and unbatched forms return the same thing.
/// </summary>
public class declarative_reads_batch_together_6729 : IAsyncLifetime
{
    private readonly ITestOutputHelper _output;
    private FisherTestDatabase theDatabase = null!;
    private IHost _host = null!;

    public declarative_reads_batch_together_6729(ITestOutputHelper output) => _output = output;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("gh6729_batching");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(Fi6729Handler))
                    .IncludeType(typeof(Fi6729BookRoomUnderPolicyHandler))
                    .IncludeType(typeof(Fi6729BookDeskRoomHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Services.AddFisher(m =>
                    {
                        m.Connection(theDatabase.ConnectionString);
                        m.AutoCreateSchemaObjects = AutoCreate.All;

                        // RoomId is discovered as a DCB tag type from this projection's identity
                        m.Projections.Add<RoomScheduleProjection>(ProjectionLifecycle.Live);
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    .IntegrateWithWolverine();
            }).StartAsync(TestContext.Current.CancellationToken);



        await using var session = theStore.LightweightSession();
        session.Store(new Fi6729Window { Week = 7, CurrentRoom = "101" });
        session.Store(new Fi6729Horizon { Id = "101", SeededThrough = 5 });
        session.Store(new Fi6729Horizon { Id = "102", SeededThrough = 9 });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        theDatabase.Dispose();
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
        var code = sourceFor<Fi6729ExtendWindow>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Query<FisherTests.Fi6729Window>(q => System.Linq.Queryable.Take(q.Query<FisherTests.Fi6729Window>(), 1));");
        code.ShouldNotContain("FirstOrDefaultAsync");
        code.ShouldNotContain("ToListAsync");

        (await invoke<Fi6729WindowRolled>(new Fi6729ExtendWindow())).ShouldBe(new Fi6729WindowRolled(7, 2));
    }

    [Fact]
    public async Task first_or_default_and_an_entity_share_one_batch()
    {
        var code = sourceFor<Fi6729AddRoom>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Query<FisherTests.Fi6729Window>(q => System.Linq.Queryable.Take(q.Query<FisherTests.Fi6729Window>(), 1));");
        code.ShouldContain(".Load<FisherTests.Fi6729Horizon>(");
        code.ShouldNotContain("LoadAsync");

        (await invoke<Fi6729RoomRead>(new Fi6729AddRoom("102"))).ShouldBe(new Fi6729RoomRead(7, 9));
        (await invoke<Fi6729RoomRead>(new Fi6729AddRoom("999"))).ShouldBe(new Fi6729RoomRead(7, null));
    }

    [Fact]
    public async Task a_lone_first_or_default_is_left_standalone()
    {
        var code = sourceFor<Fi6729ReadWindow>();

        code.ShouldNotContain("CreateBatchQuery()");
        code.ShouldContain("FirstOrDefaultAsync");

        (await invoke<Fi6729WindowRolled>(new Fi6729ReadWindow())).ShouldBe(new Fi6729WindowRolled(7, 0));
    }

    [Fact]
    public async Task an_entity_loads_by_the_value_a_strong_typed_id_wraps_in_the_batch()
    {
        var folio = new Fi6729Folio { Id = Guid.NewGuid(), Balance = 125 };
        await using (var session = theStore.LightweightSession())
        {
            session.Store(folio);
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var code = sourceFor<Fi6729CheckOut>();

        shouldBeOneBatch(code);
        code.ShouldContain(".Load<FisherTests.Fi6729Folio>(");
        code.ShouldContain(".BookingId.Value");

        (await invoke<Fi6729CheckedOut>(new Fi6729CheckOut(new Fi6729BookingId(folio.Id))))
            .ShouldBe(new Fi6729CheckedOut(125, 7));
        (await invoke<Fi6729CheckedOut>(new Fi6729CheckOut(new Fi6729BookingId(Guid.NewGuid()))))
            .ShouldBe(new Fi6729CheckedOut(null, 7));
    }

    [Fact]
    public async Task a_dcb_boundary_joins_the_batch()
    {
        var room = new RoomId(Guid.NewGuid());
        await using (var session = theStore.LightweightSession())
        {
            session.Store(new Fi6729BookingPolicy { MaximumTitleLength = 20 });
            session.Events.Append(Guid.NewGuid(), new RoomOpened(room, 2));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var code = sourceFor<Fi6729BookRoomUnderPolicy>();

        shouldBeOneBatch(code);
        code.ShouldContain(".FetchForWritingByTags<FisherTests.Dcb.ImpliedTags.RoomAvailability>(eventTagQuery);");

        await _host.InvokeMessageAndWaitAsync(new Fi6729BookRoomUnderPolicy(room, "A very long session title"));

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
            session.Store(new Fi6729FrontDesk { Room = room });
            session.Events.Append(Guid.NewGuid(), new RoomOpened(room, 2));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var code = sourceFor<Fi6729BookDeskRoom>();

        shouldBeOneBatch(code);
        code.ShouldNotContain(".FetchForWritingByTags<FisherTests.Dcb.ImpliedTags.RoomAvailability>(eventTagQuery);");
        code.ShouldContain(".Events.FetchForWritingByTags<FisherTests.Dcb.ImpliedTags.RoomAvailability>(eventTagQuery, ");

        await _host.InvokeMessageAndWaitAsync(new Fi6729BookDeskRoom("Desk session"));

        await using var query = theStore.QuerySession();
        var booked = await query.Events.QueryByTagsAsync(EventTagQuery.For(room).AndEventsOfType<RoomBooked>(),
            TestContext.Current.CancellationToken);
        booked.Single().Data.ShouldBe(new RoomBooked(room, "Desk session"));
    }
}

public class Fi6729Window
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int Week { get; set; }
    public string CurrentRoom { get; set; } = "";
}

public class Fi6729Horizon
{
    public string Id { get; set; } = null!;
    public int SeededThrough { get; set; }
}

public class Fi6729Folio
{
    public Guid Id { get; set; }
    public decimal Balance { get; set; }
}

public class Fi6729BookingPolicy
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public int MaximumTitleLength { get; set; }
}

public class Fi6729FrontDesk
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public RoomId Room { get; set; }
}

public readonly record struct Fi6729BookingId(Guid Value);

public record Fi6729ExtendWindow;
public record Fi6729ReadWindow;
public record Fi6729AddRoom(string RoomNumber);
public record Fi6729WindowRolled(int? Week, int Horizons);
public record Fi6729RoomRead(int? Week, int? SeededThrough);
public record Fi6729CheckOut(Fi6729BookingId BookingId);
public record Fi6729CheckedOut(decimal? Balance, int? Week);
public record Fi6729BookRoomUnderPolicy(RoomId Room, string Title);
public record Fi6729BookDeskRoom(string Title);

[WolverineIgnore]
public static class Fi6729Handler
{
    public static Fi6729WindowRolled Handle(Fi6729ExtendWindow _, [FirstOrDefault] Fi6729Window? window,
        [All] IReadOnlyList<Fi6729Horizon> horizons)
        => new(window?.Week, horizons.Count);

    public static Fi6729RoomRead Handle(Fi6729AddRoom added, [FirstOrDefault] Fi6729Window? window,
        [Entity(nameof(Fi6729AddRoom.RoomNumber))] Fi6729Horizon? horizon)
        => new(window?.Week, horizon?.SeededThrough);

    public static Fi6729WindowRolled Handle(Fi6729ReadWindow _, [FirstOrDefault] Fi6729Window? window)
        => new(window?.Week, 0);

    public static Fi6729CheckedOut Handle(Fi6729CheckOut command,
        [Entity(nameof(Fi6729CheckOut.BookingId))] Fi6729Folio? folio, [FirstOrDefault] Fi6729Window? window)
        => new(folio?.Balance, window?.Week);
}

[WolverineIgnore]
public static class Fi6729BookRoomUnderPolicyHandler
{
    public static EventTagQuery Load(Fi6729BookRoomUnderPolicy command)
        => EventTagQuery.For(command.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    public static RoomBooked Handle(Fi6729BookRoomUnderPolicy command, [DcbModel] RoomAvailability? room,
        [FirstOrDefault] Fi6729BookingPolicy? policy)
    {
        if (room is null || room.Booked >= room.Sessions) throw new InvalidOperationException("No free session");

        var title = policy is null || command.Title.Length <= policy.MaximumTitleLength
            ? command.Title
            : command.Title[..policy.MaximumTitleLength];

        return new RoomBooked(command.Room, title);
    }
}

[WolverineIgnore]
public static class Fi6729BookDeskRoomHandler
{
    // The tag query is built from the [FirstOrDefault] desk, so the boundary has to wait for it
    public static EventTagQuery Load(Fi6729BookDeskRoom command, Fi6729FrontDesk? desk)
        => EventTagQuery.For(desk!.Room).AndEventsOfType<RoomOpened, RoomBooked>();

    public static RoomBooked Handle(Fi6729BookDeskRoom command, [FirstOrDefault] Fi6729FrontDesk? desk,
        [All] IReadOnlyList<Fi6729Horizon> horizons, [DcbModel] RoomAvailability? room)
        => room is not null && room.Booked < room.Sessions
            ? new RoomBooked(desk!.Room, command.Title)
            : throw new InvalidOperationException("No free session");
}
