using Alba;
using IntegrationTests;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Tags;
using JasperFx.Resources;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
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

namespace Wolverine.Http.Tests.ErrorPolicies;

/// <summary>
///     GH-6575. HTTP error policies against Marten: a lost Dynamic Consistency Boundary race and a lost optimistic
///     concurrency race on a plain stream are retried on a fresh session, the 409 still answers once the retries are
///     used up, nothing a failed attempt cascaded is sent, and a request deferred to a message is answered 202 and
///     finished by the message handler. The races are real: a concurrent append lands between the endpoint's read and
///     its write.
/// </summary>
public class http_error_policies_on_marten : IAsyncLifetime
{
    private const string SchemaName = "http_error_policies";

    private IAlbaHost theHost = null!;

    private static readonly Type[] theEndpoints =
        [typeof(BookHallSeatEndpoint), typeof(BookHallSeatLaterEndpoint), typeof(IncrementTallyEndpoint)];

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(BookHallSeatLaterHandler))
                .IncludeType(typeof(HallBookingConfirmedHandler));
            opts.Discovery.IncludeAssembly(typeof(http_error_policies_on_marten).Assembly);

            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableLocalQueues();
        });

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
            x.SwaggerDoc("default", new OpenApiInfo { Title = "Error policies on Marten", Version = "default" }));

        theHost = await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            // So the sessions carry the request's correlation id, which a concurrent append is armed under
            opts.ApplyCorrelationIdHeaderToAllEndpoints = true;
            // GH-6879. These tests are about what a retry does, not about the retry budget. A request's first
            // attempt on a cold host builds the endpoint's code and the store's, which alone can take longer than
            // the default 2 seconds on a busy CI runner, and then nothing is retried
            opts.RetryBudget = TimeSpan.FromMinutes(1);

            opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("A Marten error policy endpoint", type => theEndpoints.Contains(type));
                q.Excludes.WithCondition("Not a Marten error policy endpoint", type => !theEndpoints.Contains(type));
            });
        }));

        await ((IHost)theHost).ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private IDocumentStore theStore => theHost.Services.GetRequiredService<IDocumentStore>();

    private async Task<HallId> openHall(int seats)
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

    /// <summary>
    ///     Arm <paramref name="times" /> concurrent appends in a row: each fires on the next save under the correlation
    ///     id, so that many attempts in a row lose the race
    /// </summary>
    private static IDisposable armConcurrentAppends(string correlationId, int times, Func<CancellationToken, Task> append)
    {
        var arms = new List<IDisposable>();
        var remaining = times;

        Func<CancellationToken, Task> fire = null!;
        fire = async token =>
        {
            await append(token);
            if (--remaining > 0)
            {
                lock (arms) arms.Add(ConcurrentAppends.Arm(correlationId, fire));
            }
        };

        arms.Add(ConcurrentAppends.Arm(correlationId, fire));
        return new Disposables(arms);
    }

    private sealed class Disposables(List<IDisposable> inner) : IDisposable
    {
        public void Dispose()
        {
            lock (inner)
            {
                foreach (var disposable in inner) disposable.Dispose();
            }
        }
    }

    private Func<CancellationToken, Task> someoneElseBooks(HallId hall) => async token =>
    {
        await using var concurrent = theStore.LightweightSession();
        concurrent.Events.Append(Guid.NewGuid(), new HallSeatBooked(hall, "someone else"));
        await concurrent.SaveChangesAsync(token);
    };

    private async Task<(ITrackedSession Tracked, IScenarioResult Result)> post(string url, object body,
        string correlationId, int status)
    {
        IScenarioResult? result = null;
        var tracked = await theHost.TrackActivity()
            .Timeout(TimeSpan.FromSeconds(30))
            .WithCorrelationId(correlationId)
            .DoNotAssertOnExceptionsDetected()
            .IncludeExternalTransports()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
            {
                result = await theHost.Scenario(x =>
                {
                    x.Post.Json(body).ToUrl(url);
                    x.WithRequestHeader(RequestIdMiddleware.CorrelationIdHeaderKey, correlationId);
                    x.StatusCodeShouldBe(status);
                });
            }));

        return (tracked, result!);
    }

    [Fact]
    public async Task a_lost_dcb_race_is_retried_on_a_fresh_session()
    {
        var hall = await openHall(10);
        var correlationId = Guid.NewGuid().ToString();
        using var armed = armConcurrentAppends(correlationId, 1, someoneElseBooks(hall));

        var (tracked, _) = await post("/error-policies/halls/book", new BookHallSeat(hall, "Alice"), correlationId, 204);

        tracked.ConcurrentAppends.Count.ShouldBe(1);

        // The concurrent booking and the retried one
        (await bookedSeats(hall)).ShouldBe(2);

        // The failed attempt cascaded a confirmation too, but its outbox was never committed
        tracked.Sent.MessagesOf<HallBookingConfirmed>().Count(x => x.Guest == "Alice").ShouldBe(1);
    }

    [Fact]
    public async Task two_lost_races_in_a_row_are_retried_twice()
    {
        var hall = await openHall(10);
        var correlationId = Guid.NewGuid().ToString();
        using var armed = armConcurrentAppends(correlationId, 2, someoneElseBooks(hall));

        var (tracked, _) = await post("/error-policies/halls/book", new BookHallSeat(hall, "Bob"), correlationId, 204);

        tracked.ConcurrentAppends.Count.ShouldBe(2);
        (await bookedSeats(hall)).ShouldBe(3);
        tracked.Sent.MessagesOf<HallBookingConfirmed>().Count(x => x.Guest == "Bob").ShouldBe(1);
    }

    [Fact]
    public async Task once_the_retries_are_used_up_the_conflict_is_still_a_409_and_nothing_is_sent()
    {
        var hall = await openHall(10);
        var correlationId = Guid.NewGuid().ToString();

        // Three attempts, three lost races
        using var armed = armConcurrentAppends(correlationId, 3, someoneElseBooks(hall));

        var (tracked, result) =
            await post("/error-policies/halls/book", new BookHallSeat(hall, "Carol"), correlationId, 409);

        tracked.ConcurrentAppends.Count.ShouldBe(3);
        (await result.ReadAsTextAsync()).ShouldContain("Conflict");

        // Only the three concurrent bookings
        (await bookedSeats(hall)).ShouldBe(3);
        tracked.Sent.MessagesOf<HallBookingConfirmed>().ShouldNotContain(x => x.Guest == "Carol");
    }

    [Fact]
    public async Task a_lost_race_on_a_plain_stream_is_retried()
    {
        var tallyId = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<Tally>(tallyId, new TallyStarted());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var correlationId = Guid.NewGuid().ToString();
        using var armed = armConcurrentAppends(correlationId, 1, async token =>
        {
            await using var concurrent = theStore.LightweightSession();
            concurrent.Events.Append(tallyId, new TallyIncremented());
            await concurrent.SaveChangesAsync(token);
        });

        var (tracked, _) = await post("/error-policies/tallies/increment", new IncrementTally(tallyId), correlationId, 204);
        tracked.ConcurrentAppends.Count.ShouldBe(1);

        await using var query = theStore.QuerySession();
        var tally = await query.Events.AggregateStreamAsync<Tally>(tallyId, token: TestContext.Current.CancellationToken);
        tally!.Count.ShouldBe(2);
    }

    [Fact]
    public async Task a_request_is_deferred_to_a_durable_message_and_finished_by_its_handler()
    {
        var hall = await openHall(10);
        var correlationId = Guid.NewGuid().ToString();

        // The first attempt and its one retry lose the race; the message handler, later, does not
        using var armed = armConcurrentAppends(correlationId, 2, someoneElseBooks(hall));

        var (tracked, result) = await post($"/error-policies/halls/{hall.Value}/book-later",
            new BookHallSeatLater(hall, "Dave"), correlationId, 202);

        result.Context.Response.Headers.Location.ToString().ShouldBe($"/error-policies/halls/{hall.Value}");

        // The request became its message, which the handler finished
        tracked.Executed.MessagesOf<BookHallSeatLater>().ShouldHaveSingleItem().Guest.ShouldBe("Dave");
        (await bookedSeats(hall)).ShouldBe(3);

        // Only the handler's successful booking confirmed anything
        tracked.Sent.MessagesOf<HallBookingConfirmed>().Count(x => x.Guest == "Dave").ShouldBe(1);
    }

    [Fact]
    public async Task a_request_that_wins_its_race_is_not_deferred()
    {
        var hall = await openHall(10);
        var (tracked, _) = await post($"/error-policies/halls/{hall.Value}/book-later",
            new BookHallSeatLater(hall, "Erin"), Guid.NewGuid().ToString(), 204);

        tracked.Executed.MessagesOf<BookHallSeatLater>().ShouldBeEmpty();
        (await bookedSeats(hall)).ShouldBe(1);
    }

    [Fact]
    public void the_deferral_and_the_conflict_are_in_the_endpoint_metadata()
    {
        var graph = theHost.Services.GetRequiredService<WolverineHttpOptions>().Endpoints!;
        var chain = graph.ChainFor("POST", "/error-policies/halls/{hallId}/book-later")!;

        var produces = chain.Endpoint!.Metadata.OfType<IProducesResponseTypeMetadata>().ToArray();
        produces.ShouldContain(x => x.StatusCode == 202);
        produces.ShouldContain(x => x.StatusCode == 409);
        chain.Endpoint.Metadata.OfType<DeferredToMessageMetadata>().ShouldHaveSingleItem();
    }

    [Fact]
    public void the_openapi_document_describes_the_202_and_the_409()
    {
        var document = theHost.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("default");

        var later = document.Paths["/error-policies/halls/{hallId}/book-later"].Operations![HttpMethod.Post];
        later.Responses!.Keys.ShouldContain("202");
        later.Responses["202"].Description!.ShouldContain("Location");
        later.Responses.Keys.ShouldContain("409");
        later.Responses["409"].Content!.Keys.ShouldContain("application/problem+json");

        // Retrying adds no response, and the 409 is the conflict mapping's own
        var book = document.Paths["/error-policies/halls/book"].Operations![HttpMethod.Post];
        book.Responses!.Keys.ShouldNotContain("202");
        book.Responses.Keys.ShouldContain("409");
    }
}
