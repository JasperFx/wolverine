using Alba;
using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.OpenApi;
using Shouldly;
using Swashbuckle.AspNetCore.Swagger;
using Wolverine.Http.Runtime;
using Wolverine.Http.Tests.ErrorPolicies.Marten;
using Wolverine.Marten;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Http.Tests.CommitFailures;

/// <summary>GH-6858. The host of <see cref="on_commit_failed_with_marten" />, built once for the class</summary>
public class OnCommitFailedWithMartenHost : IAsyncLifetime
{
    private const string SchemaName = "on_commit_failed";

    public IAlbaHost Host { get; private set; } = null!;

    private static readonly Type[] theEndpoints =
    [
        typeof(ReserveHallSeatEndpoint), typeof(ReserveHallSeatWithRetryEndpoint),
        typeof(ReserveHallSeatQuietlyEndpoint), typeof(ReserveHallSeatEverywhereEndpoint),
        typeof(ReserveHallSeatAnywhereEndpoint), typeof(IncrementTallyCarefullyEndpoint),
        typeof(BookHallLikeAHotelEndpoint), typeof(ReserveHallSeatPolitelyEndpoint),
        typeof(HoldHallLikeAHotelEndpoint),
        typeof(ReadHallSeatsEndpoint)
    ];

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(HoldVoidedHandler))
                .IncludeType(typeof(HallBookingConfirmedHandler))
                .IncludeType(typeof(ReserveHallSeatByMessageHandler))
                .IncludeType(typeof(ReserveHallSeatByMessageWithRetryHandler))
                .IncludeType(typeof(ReserveHallSeatByMessageGloballyHandler));

            // The global middleware strategy for message handlers
            opts.Policies.AddMiddleware(typeof(GlobalMessageCompensation),
                chain => chain.MessageType == typeof(ReserveHallSeatByMessageGlobally));
            opts.Discovery.IncludeAssembly(typeof(on_commit_failed_with_marten).Assembly);

            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();
        });

        builder.Services.AddSingleton<FakeGateway>();

        builder.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = SchemaName;
            m.DisableNpgsqlLogging = true;

            m.Events.RegisterTagType<HallId>("hall").ForAggregate<HallAvailability>();
            m.Events.AddEventType<HallOpened>();
            m.Events.AddEventType<HallSeatBooked>();
        }).IntegrateWithWolverine().UseLightweightSessions();

        builder.Services.AddWolverineHttp();
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddSwaggerGen(x =>
            x.SwaggerDoc("default", new OpenApiInfo { Title = "OnCommitFailed", Version = "default" }));

        Host = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.ApplyCorrelationIdHeaderToAllEndpoints = true;

            // GH-6879. These tests are about what a retry does, not about the retry budget. A request's first
            // attempt on a cold host builds the endpoint's code and the store's, which alone can take longer than
            // the default 2 seconds on a busy CI runner, and then nothing is retried
            opts.RetryBudget = TimeSpan.FromMinutes(1);

            // The global middleware strategy, on the two endpoints the tests point it at
            opts.AddMiddleware(typeof(DcbConflictsAreUnprocessable),
                chain => chain.Method.HandlerType == typeof(ReserveHallSeatAnywhereEndpoint) ||
                         chain.Method.HandlerType == typeof(ReserveHallSeatQuietlyEndpoint) ||
                         chain.Method.HandlerType == typeof(ReserveHallSeatPolitelyEndpoint) ||
                         // GH-6571. A read-only GET: the middleware's OnCommitFailed has no commit to catch there
                         chain.Method.HandlerType == typeof(ReadHallSeatsEndpoint));

            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("An OnCommitFailed endpoint", type => theEndpoints.Contains(type));
                q.Excludes.WithCondition("Not an OnCommitFailed endpoint", type => !theEndpoints.Contains(type));
            });
        }));
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
    }
}

/// <summary>
///     GH-6551. OnCommitFailed on Marten, for HTTP endpoints and message handlers: a real DCB or stream race makes the
///     commit fail between the endpoint's read and its write. The method sees what Before created, compensates, and
///     answers; nothing the failed unit of work cascaded is sent, and what OnCommitFailed cascades is.
/// </summary>
public class on_commit_failed_with_marten : IClassFixture<OnCommitFailedWithMartenHost>, IAsyncLifetime
{
    // GH-6858. One host for the class. Every test works under a guest name and a hall of its own, so the shared
    // FakeGateway needs no reset, and the store is reset before each test as a new host's start used to be
    private readonly IAlbaHost theHost;

    public on_commit_failed_with_marten(OnCommitFailedWithMartenHost fixture)
    {
        theHost = fixture.Host;
    }

    public async ValueTask InitializeAsync()
    {
        await ((IHost)theHost).ResetResourceState();
    }

    public ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    private IDocumentStore theStore => theHost.Services.GetRequiredService<IDocumentStore>();
    private FakeGateway theGateway => theHost.Services.GetRequiredService<FakeGateway>();

    private async Task<HallId> openHall(int seats = 10)
    {
        var hall = new HallId(Guid.NewGuid());
        await using var session = theStore.LightweightSession();
        session.Events.Append(Guid.NewGuid(), new HallOpened(hall, seats));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return hall;
    }

    private async Task<int> bookedSeats(HallId hall)
    {
        await using var session = theStore.QuerySession();
        var events = await session.Events.QueryByTagsAsync(EventTagQuery.For(hall).AndEventsOfType<HallSeatBooked>(),
            TestContext.Current.CancellationToken);
        return events.Count;
    }

    private IDisposable someoneElseBooks(string correlationId, HallId hall, int times)
    {
        var arms = new List<IDisposable>();
        var remaining = times;

        Func<CancellationToken, Task> fire = null!;
        fire = async token =>
        {
            await using var concurrent = theStore.LightweightSession();
            concurrent.Events.Append(Guid.NewGuid(), new HallSeatBooked(hall, "someone else"));
            await concurrent.SaveChangesAsync(token);

            if (--remaining > 0)
            {
                lock (arms) arms.Add(ConcurrentAppends.Arm(correlationId, fire));
            }
        };

        arms.Add(ConcurrentAppends.Arm(correlationId, fire));
        return new Disarm(arms);
    }

    private sealed class Disarm(List<IDisposable> arms) : IDisposable
    {
        public void Dispose()
        {
            lock (arms)
            {
                foreach (var arm in arms) arm.Dispose();
            }
        }
    }

    private async Task<(ITrackedSession Tracked, IScenarioResult Result)> post(string url, object body, string guest,
        string correlationId, int status)
    {
        IScenarioResult? result = null;
        var tracked = await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .WithCorrelationId(correlationId)
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                result = await theHost.Scenario(x =>
                {
                    x.Post.Json(body).ToUrl(url);
                    x.WithRequestHeader(RequestIdMiddleware.CorrelationIdHeaderKey, correlationId);
                    x.WithRequestHeader("x-guest", guest);
                    x.StatusCodeShouldBe(status);
                });
            }));

        return (tracked, result!);
    }

    private string[] holdsOf(string guest) => theGateway.Authorized.Where(x => x.StartsWith(guest + "-")).ToArray();
    private string[] voidsOf(string guest) => theGateway.Voided.Where(x => x.StartsWith(guest + "-")).ToArray();

    [Fact]
    public async Task a_synchronous_endpoint_compensates_with_what_before_created_and_answers()
    {
        var hall = await openHall();
        var guest = "alice-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);

        var (tracked, result) = await post("/commit-failures/halls/reserve", new ReserveHallSeat(hall, guest), guest,
            correlationId, 409);

        var problem = await result.ReadAsJsonAsync<ProblemDetails>();
        problem!.Title.ShouldBe("The seat was taken");

        // The hold Before placed is the one OnCommitFailed voided
        var hold = holdsOf(guest).ShouldHaveSingleItem();
        problem.Detail.ShouldBe(hold);
        voidsOf(guest).ShouldBe([hold]);

        // Only the concurrent booking landed
        (await bookedSeats(hall)).ShouldBe(1);

        // The failed unit of work's confirmation stayed in its outbox; OnCommitFailed's own cascade went out
        tracked.Sent.MessagesOf<HallBookingConfirmed>().ShouldNotContain(x => x.Guest == guest);
        tracked.Sent.MessagesOf<HoldVoided>().ShouldHaveSingleItem().AuthorizationId.ShouldBe(hold);
    }

    [Fact]
    public async Task a_commit_that_succeeds_never_calls_on_commit_failed()
    {
        var hall = await openHall();
        var guest = "bob-" + Guid.NewGuid().ToString("N")[..6];

        var (tracked, _) = await post("/commit-failures/halls/reserve", new ReserveHallSeat(hall, guest), guest,
            Guid.NewGuid().ToString(), 204);

        voidsOf(guest).ShouldBeEmpty();
        CommitFailureLog.For(guest).ShouldBeEmpty();
        tracked.Sent.MessagesOf<HallBookingConfirmed>().ShouldHaveSingleItem().Guest.ShouldBe(guest);
    }

    [Fact]
    public async Task with_a_retry_that_wins_on_commit_failed_never_runs()
    {
        var hall = await openHall();
        var guest = "carol-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);

        await post("/commit-failures/halls/reserve-with-retry", new ReserveHallSeatWithRetry(hall, guest), guest,
            correlationId, 204);

        CommitFailureLog.For(guest).ShouldBeEmpty();
        (await bookedSeats(hall)).ShouldBe(2);
    }

    [Fact]
    public async Task with_retries_on_commit_failed_runs_once_after_the_final_attempt()
    {
        var hall = await openHall();
        var guest = "dave-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 2);

        var (_, result) = await post("/commit-failures/halls/reserve-with-retry",
            new ReserveHallSeatWithRetry(hall, guest), guest, correlationId, 409);

        CommitFailureLog.For(guest).ShouldBe(["endpoint"]);

        // Each attempt ran Before again. The final attempt's hold is the one it voided
        var holds = holdsOf(guest);
        holds.Length.ShouldBe(2);
        voidsOf(guest).ShouldBe([holds.Last()]);
        (await result.ReadAsJsonAsync<ProblemDetails>())!.Detail.ShouldBe(holds.Last());
    }

    [Fact]
    public async Task an_on_commit_failed_that_answers_nothing_leaves_the_answer_to_what_comes_next()
    {
        var hall = await openHall();
        var guest = "erin-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);

        // The endpoint's own method compensates, then the global middleware answers
        var (_, result) = await post("/commit-failures/halls/reserve-quietly",
            new ReserveHallSeatQuietly(hall, guest), guest, correlationId, 422);

        CommitFailureLog.For(guest).ShouldBe(["endpoint", "global"]);
        voidsOf(guest).ShouldBe(holdsOf(guest));
        (await result.ReadAsJsonAsync<ProblemDetails>())!.Title.ShouldBe("Somebody else got there first");
    }

    [Fact]
    public async Task no_problems_from_the_endpoint_hands_the_answer_to_the_global_middleware()
    {
        var hall = await openHall();
        var guest = "olga-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);

        await post("/commit-failures/halls/reserve-politely", new ReserveHallSeatPolitely(hall, guest), guest,
            correlationId, 422);

        CommitFailureLog.For(guest).ShouldBe(["endpoint", "global"]);
    }

    [Fact]
    public async Task the_global_middleware_answers_for_an_endpoint_with_nothing_of_its_own()
    {
        var hall = await openHall();
        var guest = "frank-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);

        await post("/commit-failures/halls/reserve-anywhere", new ReserveHallSeatAnywhere(hall, guest), guest,
            correlationId, 422);

        CommitFailureLog.For(guest).ShouldBe(["global"]);
    }

    [Fact]
    public async Task only_the_most_specific_overload_of_one_type_runs_and_the_conflict_mapping_answers()
    {
        var hall = await openHall();
        var guest = "gina-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);

        // Neither method answers, so the 409 conflict mapping still does
        await post("/commit-failures/halls/reserve-everywhere", new ReserveHallSeatEverywhere(hall, guest), guest,
            correlationId, 409);

        CommitFailureLog.For(guest).ShouldBe(["endpoint-dcb"]);
    }

    [Fact]
    public async Task a_plain_stream_race_answers_with_a_typed_result()
    {
        var tallyId = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<Tally>(tallyId, new TallyStarted());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var correlationId = Guid.NewGuid().ToString();
        using var armed = ConcurrentAppends.Arm(correlationId, async token =>
        {
            await using var concurrent = theStore.LightweightSession();
            concurrent.Events.Append(tallyId, new TallyIncremented());
            await concurrent.SaveChangesAsync(token);
        });

        var (_, result) = await post("/commit-failures/tallies/increment", new IncrementTallyCarefully(tallyId),
            "tally", correlationId, 409);

        var conflict = await result.ReadAsJsonAsync<CarefulTallyConflict>();
        conflict!.TallyId.ShouldBe(tallyId);
    }

    [Fact]
    public async Task a_message_handler_compensates_on_its_only_attempt_and_completes()
    {
        var hall = await openHall();
        var guest = "hank-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);

        var tracked = await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .WithCorrelationId(correlationId)
            .DoNotAssertOnExceptionsDetected()
            .InvokeMessageAndWaitAsync(new ReserveHallSeatByMessage(hall, guest));

        CommitFailureLog.For(guest).ShouldBe(["handler"]);
        var hold = holdsOf(guest).ShouldHaveSingleItem();
        voidsOf(guest).ShouldBe([hold]);

        // Complete, with the compensation's message and not the failed booking's
        tracked.Sent.MessagesOf<HoldVoided>().ShouldHaveSingleItem().AuthorizationId.ShouldBe(hold);
        tracked.Sent.MessagesOf<HallBookingConfirmed>().ShouldNotContain(x => x.Guest == guest);
        (await bookedSeats(hall)).ShouldBe(1);
    }

    [Fact]
    public async Task a_queued_message_handler_compensates_once_after_its_retries()
    {
        var hall = await openHall();
        var guest = "ivy-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 2);

        var tracked = await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .WithCorrelationId(correlationId)
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new ReserveHallSeatByMessageWithRetry(hall, guest));

        CommitFailureLog.For(guest).ShouldBe(["handler"]);
        var holds = holdsOf(guest);
        holds.Length.ShouldBe(2);
        voidsOf(guest).ShouldBe([holds.Last()]);
        tracked.Sent.MessagesOf<HoldVoided>().ShouldHaveSingleItem();

        // Not dead lettered: the compensation completed the message
        tracked.MovedToErrorQueue.MessagesOf<ReserveHallSeatByMessageWithRetry>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_queued_message_handler_whose_retry_wins_does_not_compensate()
    {
        var hall = await openHall();
        var guest = "jack-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);

        await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .WithCorrelationId(correlationId)
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new ReserveHallSeatByMessageWithRetry(hall, guest));

        CommitFailureLog.For(guest).ShouldBeEmpty();
        (await bookedSeats(hall)).ShouldBe(2);
    }

    [Fact]
    public async Task the_hotel_shape_books_refuses_and_compensates()
    {
        var hall = await openHall();

        // Booked: a 201 with the confirmation, and no hold voided
        var booked = "kim-" + Guid.NewGuid().ToString("N")[..6];
        var (_, created) = await post("/commit-failures/halls/book-like-a-hotel", new BookHallLikeAHotel(hall, booked),
            booked, Guid.NewGuid().ToString(), 201);
        created.Context.Response.Headers.Location.ToString().ShouldContain(holdsOf(booked).Single());
        voidsOf(booked).ShouldBeEmpty();

        // Declined by the gateway, before anything is decided
        var declined = "lee-" + Guid.NewGuid().ToString("N")[..6];
        await post("/commit-failures/halls/book-like-a-hotel", new BookHallLikeAHotel(hall, declined, true),
            declined, Guid.NewGuid().ToString(), 402);

        // The room was taken between the read and the save: the hold is voided
        var raced = "max-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);
        var (_, refused) = await post("/commit-failures/halls/book-like-a-hotel", new BookHallLikeAHotel(hall, raced),
            raced, correlationId, 409);
        (await refused.ReadAsJsonAsync<ProblemDetails>())!.Title.ShouldBe("room-unavailable");
        voidsOf(raced).ShouldBe(holdsOf(raced));

        // GH-7035. Nothing was created, so the 409 has no Location
        refused.Context.Response.Headers.Location.ToString().ShouldBeEmpty();

        // The booking and the concurrent one
        (await bookedSeats(hall)).ShouldBe(2);
    }

    [Fact]
    public async Task an_accept_response_leaves_no_location_on_the_answer_to_a_failed_commit()
    {
        var hall = await openHall();

        // Accepted: a 202 with the Location of the hold
        var accepted = "nia-" + Guid.NewGuid().ToString("N")[..6];
        var (_, first) = await post("/commit-failures/halls/hold-like-a-hotel", new HoldHallLikeAHotel(hall, accepted),
            accepted, Guid.NewGuid().ToString(), 202);
        first.Context.Response.Headers.Location.ToString().ShouldContain(holdsOf(accepted).Single());

        // The room was taken between the read and the save: a 409, and nothing was accepted, so no Location
        var raced = "oto-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);
        var (_, refused) = await post("/commit-failures/halls/hold-like-a-hotel", new HoldHallLikeAHotel(hall, raced),
            raced, correlationId, 409);
        (await refused.ReadAsJsonAsync<ProblemDetails>())!.Title.ShouldBe("room-unavailable");
        refused.Context.Response.Headers.Location.ToString().ShouldBeEmpty();
        voidsOf(raced).ShouldBe(holdsOf(raced));
    }

    [Fact]
    public async Task global_message_middleware_compensates_with_a_side_effect()
    {
        var hall = await openHall();
        var guest = "nina-" + Guid.NewGuid().ToString("N")[..6];
        var correlationId = Guid.NewGuid().ToString();
        using var armed = someoneElseBooks(correlationId, hall, 1);

        var tracked = await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .WithCorrelationId(correlationId)
            .DoNotAssertOnExceptionsDetected()
            .InvokeMessageAndWaitAsync(new ReserveHallSeatByMessageGlobally(hall, guest));

        CommitFailureLog.For(guest).ShouldBe(["global", "side-effect"]);
        tracked.Sent.MessagesOf<HallBookingConfirmed>().ShouldNotContain(x => x.Guest == guest);
    }

    [Fact]
    public void the_openapi_document_describes_what_on_commit_failed_answers_with()
    {
        var document = theHost.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("default");

        // A ProblemDetails return is a 409 problem
        var reserve = document.Paths["/commit-failures/halls/reserve"].Operations![HttpMethod.Post];
        reserve.Responses!.Keys.ShouldContain("409");
        reserve.Responses["409"].Content!.Keys.ShouldContain("application/problem+json");

        // [ProducesResponseType] on the global middleware's method
        var anywhere = document.Paths["/commit-failures/halls/reserve-anywhere"].Operations![HttpMethod.Post];
        anywhere.Responses!.Keys.ShouldContain("422");
        anywhere.Responses["422"].Content!.Keys.ShouldContain("application/problem+json");

        // A typed result describes itself. It shares the 409 with the conflict mapping, so the endpoint's metadata
        // has both, and a generator that shows one body per status shows one of them
        var tally = document.Paths["/commit-failures/tallies/increment"].Operations![HttpMethod.Post];
        tally.Responses!.Keys.ShouldContain("409");

        var graph = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!;
        graph.ChainFor("POST", "/commit-failures/tallies/increment")!.Endpoint!.Metadata
            .OfType<Microsoft.AspNetCore.Http.Metadata.IProducesResponseTypeMetadata>()
            .ShouldContain(x => x.StatusCode == 409 && x.Type == typeof(CarefulTallyConflict));
    }

    [Fact]
    public async Task global_on_commit_failed_middleware_leaves_a_read_only_get_alone()
    {
        // GH-6571. AutoApplyTransactions() leaves a GET that changes nothing out of the transaction, so the global
        // middleware's OnCommitFailed has no commit to catch: nothing in the code, nothing in OpenAPI
        var graph = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!;
        var chain = graph.ChainFor("GET", "/commit-failures/halls/{id}/seats")!;
        chain.IsTransactional.ShouldBeFalse();
        chain.As<JasperFx.CodeGeneration.ICodeFile>().InitializeSynchronously(graph.Rules, graph, theHost.Services);
        chain.SourceCode!.ShouldNotContain("OnCommitFailed");
        chain.SourceCode!.ShouldNotContain("SaveChangesAsync");

        var document = theHost.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("default");
        var read = document.Paths["/commit-failures/halls/{id}/seats"].Operations![HttpMethod.Get];
        read.Responses!.Keys.ShouldNotContain("422");
        read.Responses.Keys.ShouldNotContain("409");

        var id = Guid.NewGuid();
        var result = await theHost.Scenario(x =>
        {
            x.Get.Url($"/commit-failures/halls/{id}/seats");
            x.StatusCodeShouldBeOk();
        });
        (await result.ReadAsTextAsync()).ShouldBe(id.ToString());
    }

    [Fact]
    public void the_generated_code_catches_around_the_commit_only()
    {
        var graph = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!;
        var chain = graph.ChainFor("POST", "/commit-failures/halls/reserve")!;
        chain.As<JasperFx.CodeGeneration.ICodeFile>().InitializeSynchronously(graph.Rules, graph, theHost.Services);

        var code = chain.SourceCode!;
        var tryIndex = code.IndexOf("GH-6551. OnCommitFailed methods run if the commit below fails", StringComparison.Ordinal);
        tryIndex.ShouldBeGreaterThan(0);

        // The endpoint ran before the try, and the commit is the try
        code.IndexOf("ReserveHallSeatEndpoint.Post(", StringComparison.Ordinal).ShouldBeLessThan(tryIndex);
        code.IndexOf("SaveChangesAsync", tryIndex, StringComparison.Ordinal).ShouldBeGreaterThan(tryIndex);
        code.ShouldContain("catch (JasperFx.Events.DcbConcurrencyException commitFailureDcbConcurrencyException)");
    }
}
