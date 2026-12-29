using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using ActorTests.Backends;
using ActorTests.Specs;
using Bobcat;
using Bobcat.Runtime;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Http;
using Wolverine.RDBMS;
using Wolverine.SignalR;
using Wolverine.Util;

namespace ActorTests.Recipes;

/// <summary>An import's rows, held back until a specification lets them through</summary>
public class GatedImportSource : IImportSource
{
    private TaskCompletionSource _gate = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Shut() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public void Open() => _gate.TrySetResult();

    public async IAsyncEnumerable<string> ReadRowsAsync(Guid importId, int rows,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        await _gate.Task.WaitAsync(cancellation);
        for (var i = 1; i <= rows; i++)
        {
            yield return $"row {i}";
        }
    }
}

/// <summary>Authentication for the specifications: the bearer token is the user's name</summary>
internal class TokenIsTheUser(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "TokenIsTheUser";

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var header = Context.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal)) return Task.FromResult(AuthenticateResult.NoResult());

        var identity = new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, header["Bearer ".Length..])], Scheme.Name);
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
    }
}

/// <summary>
///     The client push recipe (ClientPush.cs) on one node: the Order and CsvImport actors, the hub clients connect to
///     and POST /imports, on a real Kestrel port, which SignalR needs
/// </summary>
public class ClientPushSpecHost : IAsyncLifetime
{
    private const string Schema = "actor_recipes_push";
    private static readonly PostgresqlActors Backend = new();

    public WebApplication Host { get; private set; } = null!;

    public int Port { get; } = PortFinder.GetAvailablePort();

    public GatedImportSource Rows { get; } = new();

    public HttpClient Http { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.ListenLocalhost(Port));

        builder.Services.AddAuthentication(TokenIsTheUser.SchemeName)
            .AddScheme<AuthenticationSchemeOptions, TokenIsTheUser>(TokenIsTheUser.SchemeName, null);
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton<IImportSource>(Rows);

        builder.Host.UseWolverine(opts =>
        {
            #region sample_actor_push_configuration

            // A hub of the application's own, for the methods that join a client to an actor's group
            opts.UseSignalR<UpdatesHub>();

            // Every WebSocketMessage goes out through SignalR
            opts.Publish(x =>
            {
                x.MessagesImplementing<WebSocketMessage>();
                x.ToSignalR();
            });

            // Hears the progress of every long-running step
            opts.Services.AddSingleton<IActorProgressObserver, PushImportProgress>();

            #endregion

            opts.ApplicationAssembly = typeof(Order).Assembly;
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType<Order>()
                .IncludeType<CsvImport>();
            opts.AddSagaType(typeof(Order));
            opts.AddSagaType(typeof(CsvImport));

            opts.Services.CaptureLogs();

            // What is pushed goes to the clients' own connections, where no tracked session can see it arrive
            opts.Tracking.IgnoreEndpoint(new Uri("signalr://wolverine"));

            Backend.PersistMessages(opts, Schema);

            opts.UseActors(actors =>
            {
                actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "push", 2));
                actors.ReminderPollingTime = 1.Hours();
            });

            opts.Services.AddResourceSetupOnStartup();
        });

        builder.Services.AddWolverineHttp();

        var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();

        app.MapWolverineSignalRHub<UpdatesHub>("/updates");
        app.MapWolverineEndpoints(opts => opts.CustomizeHttpEndpointDiscovery(q =>
        {
            q.Excludes.WithCondition("Not the import endpoint", t => t != typeof(ImportEndpoints));
            q.Includes.WithCondition("The import endpoint", t => t == typeof(ImportEndpoints));
        }));

        await app.StartAsync();
        Host = app;

        await Host.ResetResourceState();

        Http = new HttpClient { BaseAddress = new Uri($"http://localhost:{Port}") };
    }

    public async ValueTask DisposeAsync()
    {
        Rows.Open();
        Http.Dispose();
        await Host.StopAsync();
        await Host.DisposeAsync();
    }
}

/// <summary>
///     A browser or a mobile app, as far as the server can tell: one SignalR connection of a signed-in user, the hub
///     methods it calls, and what it is pushed
/// </summary>
public sealed class FollowingClient : IAsyncDisposable
{
    private readonly HubConnection _connection;
    private readonly ConcurrentQueue<(string Type, JsonElement Data)> _pushed = new();

    public FollowingClient(int port, string user)
    {
        _connection = new HubConnectionBuilder()
            .WithUrl($"http://localhost:{port}/updates", x => x.AccessTokenProvider = () => Task.FromResult<string?>(user))
            .Build();

        // Wolverine's SignalR transport sends each message as a CloudEvents document: the message's name is its type,
        // the message itself its data
        _connection.On<string>("ReceiveMessage", json =>
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            _pushed.Enqueue((root.GetProperty("type").GetString()!, root.GetProperty("data").Clone()));
        });
    }

    public bool IsConnected => _connection.State == HubConnectionState.Connected;

    public Task ConnectAsync() => _connection.StartAsync();

    public Task DisconnectAsync() => _connection.StopAsync();

    public Task<JsonElement> WatchOrderAsync(Guid order) => _connection.InvokeAsync<JsonElement>("WatchOrder", order);

    public Task WatchImportAsync(Guid import) => _connection.InvokeAsync("WatchImport", import);

    public JsonElement[] Pushed(string type) => _pushed.Where(x => x.Type == type).Select(x => x.Data).ToArray();

    public int PushedCount => _pushed.Count;

    public ValueTask DisposeAsync() => _connection.DisposeAsync();
}

// GH-6958, part 1, decided 12/29: pushing an actor's changes to browser and mobile clients is a recipe, with no API of
// its own, and it covers the progress of a long-running step too. These specifications run the recipe's sample
// (ClientPush.cs) with real SignalR connections, the way a browser holds one.
//
// From the Pending specifications (Planned/client_push_and_callbacks_6958.cs, now gone):
// - "a failed message pushes nothing" is not here. A message cascaded by a handler that fails is never sent, which is
//   Wolverine's own behaviour and not something the recipe adds
// - "a disconnected client misses the message" became "a client that reconnects starts from the saved state": nothing
//   is kept for it, and it is answered with where the actor stands when it follows again
// - CHANGED: a client joins through a method of the application's own hub, which answers with the actor's saved
//   state, so a refusal reaches the client as a HubException. An actor that doesn't exist is refused in the same words
// - Added: the progress of a long-running step, pushed to the client that started it (the second open question)
[BobcatFeature("Pushing an actor's changes to clients")]
public class pushing_an_actors_changes_to_clients(ClientPushSpecHost app)
    : ActorVocabulary(app.Host), IClassFixture<ClientPushSpecHost>, IAsyncDisposable
{
    private const string OrderStatusChangedType = "order_status_changed";
    private const string ImportProgressedType = "import_progressed";

    private readonly Guid theOrder = Guid.NewGuid();
    private readonly Guid anotherOrder = Guid.NewGuid();
    private readonly Guid theImport = Guid.NewGuid();

    private readonly Dictionary<string, FollowingClient> _clients = new();
    private string? _answeredStatus;
    private string? _refusal;

    public async ValueTask DisposeAsync()
    {
        app.Rows.Open();
        foreach (var client in _clients.Values)
        {
            await client.DisposeAsync();
        }
    }

    [BobcatSpec(Rule = "What an actor publishes to its group reaches every client following that actor, once the actor's state is saved")]
    public async Task a_client_following_an_order_hears_that_it_shipped()
    {
        await GivenPlaced("alice", theOrder);
        await GivenFollowingTheOrder("alice", theOrder);

        await WhenReceived(new ShipOrder(theOrder));

        await ThenTheOrderIsSavedAs(theOrder, "shipped");
        await ThenPushedTheOrderStatus("alice", theOrder, "shipped");
    }

    [BobcatSpec(Rule = "What an actor publishes to its group reaches every client following that actor, once the actor's state is saved")]
    public async Task a_client_following_another_order_hears_nothing()
    {
        await GivenPlaced("alice", theOrder);
        await GivenPlaced("bob", anotherOrder);
        await GivenFollowingTheOrder("alice", theOrder);
        await GivenFollowingTheOrder("bob", anotherOrder);

        await WhenReceived(new ShipOrder(theOrder));

        await ThenPushedTheOrderStatus("alice", theOrder, "shipped");
        await ThenPushedNothing("bob");
    }

    [BobcatSpec(Rule = "A client follows an actor only when the application's own check allows it")]
    public async Task a_client_follows_its_own_order_and_is_answered_with_where_it_stands()
    {
        await GivenPlaced("alice", theOrder);

        await WhenAsksToFollowTheOrder("alice", theOrder);

        ThenAnsweredWithTheStatus("placed");
    }

    [BobcatSpec(Rule = "A client follows an actor only when the application's own check allows it")]
    public async Task a_client_cannot_follow_somebody_elses_order()
    {
        await GivenPlaced("alice", theOrder);

        await WhenAsksToFollowTheOrder("bob", theOrder);

        ThenRefused("You can't follow this order");
    }

    [BobcatSpec(Rule = "A client follows an actor only when the application's own check allows it")]
    public async Task a_client_that_was_refused_hears_nothing()
    {
        await GivenPlaced("alice", theOrder);
        await GivenAskedToFollowTheOrderAndWasRefused("bob", theOrder);

        await WhenReceived(new ShipOrder(theOrder));

        await ThenTheOrderIsSavedAs(theOrder, "shipped");
        await ThenPushedNothing("bob");
    }

    [BobcatSpec(Rule = "A client follows an actor only when the application's own check allows it")]
    public async Task an_order_that_does_not_exist_is_refused_in_the_same_words()
    {
        await WhenAsksToFollowTheOrder("bob", theOrder);

        ThenRefused("You can't follow this order");
    }

    [BobcatSpec(Rule = "Delivery is best effort and nothing is kept for a client that is away: one that reconnects starts from the actor's saved state")]
    public async Task a_client_that_reconnects_starts_from_the_saved_state()
    {
        await GivenPlaced("alice", theOrder);
        await GivenFollowingTheOrder("alice", theOrder);
        await GivenLostItsConnection("alice");
        await GivenReceived(new ShipOrder(theOrder));

        await WhenConnectsAgainAndAsksToFollowTheOrder("alice", theOrder);

        ThenAnsweredWithTheStatus("shipped");
        await ThenPushedNothing("alice");
    }

    [BobcatSpec(Rule = "The progress of a long-running step is pushed to the client that started it")]
    public async Task the_client_that_started_an_import_follows_its_progress()
    {
        await GivenStartedAnImport("alice", theImport, 4);
        await GivenFollowingTheImport("alice", theImport);

        WhenTheImportsRowsAreRead();

        await ThenPushedTheImportsProgress("alice", theImport, "Completed", 4, 4);
    }

    [BobcatSpec(Rule = "The progress of a long-running step is pushed to the client that started it")]
    public async Task another_user_cannot_follow_the_import()
    {
        await GivenStartedAnImport("alice", theImport, 4);

        await WhenAsksToFollowTheImport("bob", theImport);

        ThenRefused("You can't follow this import");
    }

    // ---- arrange ---------------------------------------------------------------------------

    [Given("{customer} has placed the order {order}")]
    public Task GivenPlaced(string customer, Guid order) => GivenReceived(new PlaceOrder(order, customer));

    [Given("{user}'s client is connected and following the order {order}")]
    public async Task GivenFollowingTheOrder(string user, Guid order) =>
        await (await connectedClientAsync(user)).WatchOrderAsync(order);

    [Given("{user}'s client has asked to follow the order {order}, and was refused")]
    public async Task GivenAskedToFollowTheOrderAndWasRefused(string user, Guid order)
    {
        await askToFollowTheOrderAsync(user, order);
        SpecAssert.Fact(_refusal != null, "the client was refused");
    }

    [Given("{user}'s client has lost its connection")]
    public Task GivenLostItsConnection(string user) => _clients[user].DisconnectAsync();

    [Given("{user} has started the import {import} of {rows} rows with POST /imports, and was answered 202 Accepted")]
    public async Task GivenStartedAnImport(string user, Guid import, int rows)
    {
        app.Rows.Shut();

        using var request = new HttpRequestMessage(HttpMethod.Post, "/imports");
        request.Content = JsonContent.Create(new StartImport(import, rows));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user);
        using var response = await app.Http.SendAsync(request);
        SpecAssert.Check("status", (int)response.StatusCode, 202);

        // The import is created by its starting message, after the 202: the status endpoint answers once it is there
        var location = response.Headers.Location?.ToString() ?? $"/imports/{import}/status";
        await SpecAssert.EventuallyAsync("the status endpoint", () => statusOfAsync(location, user), 200, timeout: Timeout);
    }

    [Given("{user}'s client is connected and following the import {import}")]
    public async Task GivenFollowingTheImport(string user, Guid import) =>
        await (await connectedClientAsync(user)).WatchImportAsync(import);

    // ---- act -------------------------------------------------------------------------------

    [When("{user}'s client asks to follow the order {order}")]
    public Task WhenAsksToFollowTheOrder(string user, Guid order) => askToFollowTheOrderAsync(user, order);

    [When("{user}'s client connects again and asks to follow the order {order}")]
    public Task WhenConnectsAgainAndAsksToFollowTheOrder(string user, Guid order) => askToFollowTheOrderAsync(user, order);

    [When("{user}'s client asks to follow the import {import}")]
    public async Task WhenAsksToFollowTheImport(string user, Guid import)
    {
        var client = await connectedClientAsync(user);
        try
        {
            await client.WatchImportAsync(import);
            _refusal = null;
        }
        catch (HubException e)
        {
            _refusal = e.Message;
        }
    }

    [When("the import's rows are read to the end")]
    public void WhenTheImportsRowsAreRead() => app.Rows.Open();

    // ---- assert ----------------------------------------------------------------------------

    [Then("the client is answered with the order's status, {status}")]
    public void ThenAnsweredWithTheStatus(string status)
    {
        SpecAssert.Check("refused", _refusal, null);
        SpecAssert.Check("status", _answeredStatus, status);
    }

    [Then("the client is refused: {reason}")]
    public void ThenRefused(string reason) =>
        SpecAssert.Fact(_refusal?.Contains(reason) == true, $"the client was refused with '{reason}', not '{_refusal ?? "(not refused)"}'");

    [Then("the order {order} is saved as {status}")]
    public async Task ThenTheOrderIsSavedAs(Guid order, string status) =>
        SpecAssert.Check("status", (await theRegistry.StateAsync<Order>(order))?.Status, status);

    [Then("{user}'s client is pushed that the order {order} is {status}")]
    public Task ThenPushedTheOrderStatus(string user, Guid order, string status) =>
        SpecAssert.EventuallyAsync("pushed statuses", () => string.Join(", ", _clients[user].Pushed(OrderStatusChangedType)
            .Where(x => x.GetProperty("orderId").GetGuid() == order)
            .Select(x => x.GetProperty("status").GetString())), status, timeout: Timeout);

    [Then("{user}'s client is pushed nothing")]
    public async Task ThenPushedNothing(string user)
    {
        // Nothing arriving can only be seen by waiting a little
        await Task.Delay(250.Milliseconds());
        SpecAssert.Check("pushed", _clients[user].PushedCount, 0);
    }

    [Then("{user}'s client is pushed the progress of the import {import}, ending {state} at {processed} of {total}")]
    public Task ThenPushedTheImportsProgress(string user, Guid import, string state, long processed, long total) =>
        SpecAssert.EventuallyAsync("last progress", () =>
        {
            var last = _clients[user].Pushed(ImportProgressedType)
                .LastOrDefault(x => x.GetProperty("importId").GetGuid() == import && x.GetProperty("state").GetString() == state);

            return last.ValueKind == JsonValueKind.Undefined
                ? "(none yet)"
                : $"{state} at {last.GetProperty("processed").GetInt64()} of {last.GetProperty("total").GetInt64()}";
        }, $"{state} at {processed} of {total}", timeout: Timeout);

    // ---- how ---------------------------------------------------------------------------------

    private async Task<FollowingClient> connectedClientAsync(string user)
    {
        if (!_clients.TryGetValue(user, out var client))
        {
            client = new FollowingClient(app.Port, user);
            _clients[user] = client;
        }

        if (!client.IsConnected) await client.ConnectAsync();
        return client;
    }

    private async Task askToFollowTheOrderAsync(string user, Guid order)
    {
        var client = await connectedClientAsync(user);
        try
        {
            var answer = await client.WatchOrderAsync(order);
            _answeredStatus = answer.GetProperty("status").GetString();
            _refusal = null;
        }
        catch (HubException e)
        {
            _answeredStatus = null;
            _refusal = e.Message;
        }
    }

    private async Task<int> statusOfAsync(string location, string user)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, location);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", user);
        using var response = await app.Http.SendAsync(request);
        return (int)response.StatusCode;
    }
}
