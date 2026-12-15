// AOT smoke test #6 (GH-4825) — see the csproj header for the full story. Boots a MARTEN-backed Wolverine.Http host
// inside a REAL Native AOT binary, then serves an endpoint that starts a Marten stream through IStartStream
// and one that returns Results<Ok<T>, ProblemHttpResult>. Exit 0 only when both answer and the stream exists.
//
// GH-6569. Plus the shapes of a real Native AOT application (CritterStackSamples/NativeAotOrders) that no lane had:
// [WriteAggregate] and [ReadAggregate] over an inline Snapshot<,>, Validate returning ProblemDetails and an
// IEnumerable<string> Validate, malformed, empty and wrong-typed bodies (each a 422 since GH-6619, never a 500), [Entity],
// CreationResponse<T> and AcceptResponse, and a cascade through a durable local queue with a source generated
// message serializer. And, by booting at all, GH-6566's startup check of every type read or written as JSON.
//
// `codegen write` refreshes the committed pre-gen under Internal/Generated/ — run it under plain
// `dotnet run` from THIS directory, never from the native binary.
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using IntegrationTests;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Wolverine;
using Wolverine.Http;
using Wolverine.Http.Marten;
using Wolverine.Marten;
using Wolverine.Persistence;

var isCli = args.Length > 0 && args[0] is "codegen" or "describe" or "help" or "?";

// Servers, not a literal: it is the one place that knows this repo's docker-compose Postgres is on 5433
// rather than Marten's 5432, and it honours the WOLVERINE_POSTGRES override each parallelized CI worker
// lane sets. The file is dependency-free, so it links into a PublishAot project unchanged.
var connectionString = Servers.PostgresConnectionString;

var builder = WebApplication.CreateSlimBuilder(args);

builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.TypeInfoResolverChain.Insert(0, AotMartenJsonContext.Default));

builder.Services.AddMarten(opts =>
    {
        opts.Connection(connectionString);
        // A schema per run, so a database left behind by a previous run cannot satisfy the assertions.
        opts.DatabaseSchemaName = $"aot_marten_{Guid.NewGuid():n}";
        opts.UseSystemTextJsonForSerialization(configure: o => o.TypeInfoResolverChain.Insert(0, AotMartenJsonContext.Default));

        // Marten, not Wolverine: StorageFeatures.Build closes DocumentMappingBuilder<T> with
        // CloseAndBuildAs, so a document type whose mapping is first demanded at RUNTIME throws
        // NotSupportedException ("missing native code or metadata") in a native image. Registering it
        // here makes ILC generate the instantiation. Left explicit, with this note, because the handler
        // below stores an AotPing and the failure it would otherwise hit has nothing to do with the
        // rooting this lane is testing.
        opts.Schema.For<AotPing>();

        // GH-6569. The [Entity] endpoint's document, the cart's events, and the cart itself as an inline snapshot. The
        // two-argument form names the identity type, so nothing is closed over it at runtime
        opts.Schema.For<AotShipmentNotice>();
        opts.Events.AddEventType<AotCartPlaced>();
        opts.Events.AddEventType<AotCartCheckedOut>();
        opts.Projections.Snapshot<AotCart, Guid>(SnapshotLifecycle.Inline);
    })
    // Registers Envelope as a Marten document (failure 3).
    .IntegrateWithWolverine()
    .ApplyAllDatabaseChangesOnStartup();

builder.Host.UseWolverine(opts =>
{
    opts.ServiceName = "aot-marten-smoke";

    // GH-4843. BALANCED, deliberately, and the only native lane that is. Every store-backed lane ran Solo,
    // and in Solo the agent messaging path is never used: agents start locally and the leader's assignment
    // messages never route. That is why the fourteen unrooted MessageRouter<T> closes over the framework's
    // own agent messages (GH-4825 item 4, fixed in #4842) were found by a user and not by this repository.
    // A single Balanced node still runs NodeAgentController, still elects itself leader, still evaluates
    // assignments and still routes the assignment messages -- it just has nothing to hand off to. The
    // leadership and assignment waits after StartAsync are what make that path load-bearing rather than
    // incidental. One measured limit, so nobody over-reads this lane: with those fourteen factories
    // stripped out it still boots and passes, on net9.0 and net10.0 alike. It covers the clustered path
    // in a native image; it does not reproduce that particular failure.
    opts.Durability.Mode = DurabilityMode.Balanced;
    // GH-4825. The MESSAGE-handler half of the side-effect failure. SideEffectPolicy is applied to handler
    // chains and HTTP chains by two different registries, each emitting its own rooting block, so a fix
    // proven only through an endpoint leaves the handler path untested.
    opts.Discovery.DisableConventionalDiscovery()
        .IncludeType(typeof(AotMartenHandler))
        .IncludeType(typeof(NotifyAotCustomerHandler));

    opts.Policies.AutoApplyTransactions();

    // GH-6569. The checkout endpoint cascades NotifyAotCustomer to a DURABLE local queue, so its body is written to the
    // inbox and read back by Wolverine's System.Text.Json serializer -- from this source generated context alone, with
    // no reflection to fall back on
    opts.UseSystemTextJsonForSerialization(AotMartenJsonContext.Default);
    opts.Policies.UseDurableLocalQueues();

    if (!isCli)
    {
        opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static;
        opts.Services.CritterStackDefaults(cr =>
        {
            cr.Production.AssertAllPreGeneratedTypesExist = true;
            cr.Development.AssertAllPreGeneratedTypesExist = true;
        });
    }
});

builder.Services.AddWolverineHttp();
builder.WebHost.UseUrls("http://127.0.0.1:0");

var app = builder.Build();

// Before the CLI branch, so `codegen write` sees the endpoints. Failures 1 and 2 throw from here.
app.MapWolverineEndpoints();

if (isCli)
{
    return await app.RunJasperFxCommands(args);
}

try
{
    await app.StartAsync();

    // GH-4810. Every type the generated registries root has to have survived ILC. RootedTypes() names them with
    // typeof tokens in a method this line calls BY NAME, so it stays alive without reflection -- the roots type
    // itself is invisible to reflection in a native image -- and a root that was emitted but never generated
    // (a [DynamicDependency] over a value-type instantiation, GH-4805) fails here instead of in production.
    var rooted = new Internal.Generated.WolverineHandlers.GeneratedHandlerRegistry().RootedTypes()
        .Concat(new Internal.Generated.WolverineHandlers.GeneratedHttpEndpointRegistry().RootedTypes())
        .ToArray();
    if (rooted.Length == 0)
    {
        await Console.Error.WriteLineAsync(
            "FAIL: the generated registries root nothing, so the check below would pass vacuously. Regenerate the pre-gen with `codegen write`.");
        return 1;
    }

    var unrooted = Wolverine.Configuration.AotRootVerification.Verify(rooted);
    if (unrooted.Count > 0)
    {
        await Console.Error.WriteLineAsync(
            $"FAIL: {unrooted.Count} of {rooted.Length} rooted types did not survive ILC:{Environment.NewLine}  " +
            string.Join(Environment.NewLine + "  ", unrooted));
        return 1;
    }

    var address = app.Urls.FirstOrDefault();
    if (address == null)
    {
        await Console.Error.WriteLineAsync("FAIL: the host booted but reported no server address.");
        return 1;
    }

    // GH-4843. The clustered half of this lane. A Balanced node that boots is not evidence that the
    // leader's assignment pass works in a native image; one that has assumed leadership AND been assigned
    // the durability agent has run NodeAgentController's election, EvaluateAssignments and the AssignAgent
    // round trip through the message router. Both are polled, because both happen after StartAsync
    // returns.
    if (!await app.WaitUntilAssumesLeadershipAsync(TimeSpan.FromSeconds(30)))
    {
        await Console.Error.WriteLineAsync("FAIL: the Balanced node never assumed leadership.");
        return 1;
    }

    if (!await waitForAgentAsync(app, PersistenceConstants.AgentScheme, TimeSpan.FromSeconds(30)))
    {
        await Console.Error.WriteLineAsync(
            $"FAIL: the leader never assigned itself a '{PersistenceConstants.AgentScheme}' agent. Running agents: {string.Join(", ", app.RunningAgents())}");
        return 1;
    }

    using var client = new HttpClient();

    var id = Guid.NewGuid();
    var started = await client.PostAsync($"{address}/aot/orders/{id}", content: null);
    if (started.StatusCode != HttpStatusCode.Created)
    {
        await Console.Error.WriteLineAsync($"FAIL: the IStartStream endpoint answered {(int)started.StatusCode}, expected 201.");
        return 1;
    }

    var ok = await client.GetAsync($"{address}/aot/pings/{id}");
    if (ok.StatusCode != HttpStatusCode.OK)
    {
        await Console.Error.WriteLineAsync($"FAIL: the Results<Ok<T>, ProblemHttpResult> endpoint answered {(int)ok.StatusCode}, expected 200.");
        return 1;
    }

    // GH-4825. The message-handler side effect, through the HANDLER registry's rooting block rather than
    // the HTTP one. IMartenOp declares Execute itself, where IStartStream inherits it from IMartenOp, so
    // between them the two halves cover both arms of SideEffectPolicy.findMethod's lookup.
    var recorded = Guid.NewGuid();
    await app.Services.GetRequiredService<IMessageBus>().InvokeAsync(new RecordAotPing(recorded));

    // Vacuity guard: a 201 only proves the endpoint ran. The side effects must actually have run.
    await using (var session = app.Services.GetRequiredService<IDocumentStore>().LightweightSession())
    {
        var events = await session.Events.FetchStreamAsync(id);
        if (events.Count != 1)
        {
            await Console.Error.WriteLineAsync($"FAIL: expected the endpoint's IStartStream to append 1 event, found {events.Count}.");
            return 1;
        }

        if (await session.LoadAsync<AotPing>(recorded) == null)
        {
            await Console.Error.WriteLineAsync("FAIL: the handler returned an IMartenOp but no AotPing document was stored.");
            return 1;
        }
    }

    // GH-6569. The shapes of a real Native AOT application, every failure gathered before the lane reports
    var failures = await probeCartShapesAsync(client, address);

    // Also part of the clustered path: a Balanced node stops its agents and releases leadership on the way
    // out, which is StopAgents and its siblings through the same routers.
    await app.StopAsync();

    if (failures.Count > 0)
    {
        await Console.Error.WriteLineAsync("FAIL: " + string.Join(Environment.NewLine + "FAIL: ", failures));
        return 1;
    }

    Console.WriteLine("OK: Native AOT Marten HTTP boot (Balanced, leader, durability agent assigned) + IStartStream + Results<Ok<T>, ProblemHttpResult> + handler IMartenOp + [WriteAggregate]/[ReadAggregate] over an inline snapshot + Validate + malformed bodies + [Entity] + CreationResponse/AcceptResponse + durable local cascade smoke passed.");
    return 0;
}
catch (Exception e)
{
    await Console.Error.WriteLineAsync("FAIL: Native AOT Marten HTTP smoke crashed:");
    await Console.Error.WriteLineAsync(e.ToString());
    return 1;
}

// GH-6569. Each probe states what it expects and why; a failure is recorded, not thrown, so one run reports them all
static async Task<List<string>> probeCartShapesAsync(HttpClient client, string address)
{
    var failures = new List<string>();

    async Task<HttpResponseMessage> expectAsync(string probe, Func<Task<HttpResponseMessage>> request, HttpStatusCode expected,
        string? mediaType = null)
    {
        var response = await request();
        if (response.StatusCode != expected ||
            (mediaType != null && response.Content.Headers.ContentType?.MediaType != mediaType))
        {
            var body = await response.Content.ReadAsStringAsync();
            failures.Add(
                $"{probe} answered {(int)response.StatusCode} ({response.Content.Headers.ContentType?.MediaType ?? "no content type"}) with '{body}', expected {(int)expected}{(mediaType == null ? "" : " " + mediaType)}.");
        }

        return response;
    }

    Task<HttpResponseMessage> postJson(string url, string json)
        => client.PostAsync(url, new StringContent(json, Encoding.UTF8, "application/json"));

    // CreationResponse<Guid> from an endpoint that starts a stream, past an IEnumerable<string> Validate
    var placed = await expectAsync("Placing a cart", () => postJson($"{address}/aot/carts", "{\"customer\":\"Ada\",\"total\":42.5}"),
        HttpStatusCode.Created);
    if (placed.StatusCode != HttpStatusCode.Created) return failures;

    using var created = JsonDocument.Parse(await placed.Content.ReadAsStringAsync());
    var cartId = created.RootElement.GetProperty("value").GetGuid();

    // The IEnumerable<string> Validate refusing: a 400 whose errors are the string[] of messages
    var invalid = await expectAsync("An invalid cart", () => postJson($"{address}/aot/carts", "{\"customer\":\"\",\"total\":0}"),
        HttpStatusCode.BadRequest, "application/problem+json");
    var invalidBody = await invalid.Content.ReadAsStringAsync();
    if (invalid.StatusCode == HttpStatusCode.BadRequest && !invalidBody.Contains("Customer is required"))
    {
        failures.Add($"An invalid cart's 400 did not carry the Validate messages: '{invalidBody}'.");
    }

    // A body that cannot be read is the client's fault: a 422 ProblemDetails (GH-6619; 400 before), never a 500 with an empty body
    foreach (var (name, json) in new[] { ("malformed", "{\"customer\":"), ("empty", ""), ("wrong-typed", "{\"total\":\"abc\"}") })
    {
        await expectAsync($"A {name} body", () => postJson($"{address}/aot/carts", json), HttpStatusCode.UnprocessableEntity,
            "application/problem+json");
    }

    // [ReadAggregate] over the inline snapshot
    var read = await expectAsync("Reading the cart", () => client.GetAsync($"{address}/aot/carts/{cartId}"), HttpStatusCode.OK);
    if (read.StatusCode == HttpStatusCode.OK && !(await read.Content.ReadAsStringAsync()).Contains("\"customer\":\"Ada\""))
    {
        failures.Add("The [ReadAggregate] endpoint did not return the cart's snapshot.");
    }

    // [WriteAggregate] with AcceptResponse, appending an event and cascading NotifyAotCustomer to a durable local queue
    await expectAsync("Checking out the cart", () => client.PostAsync($"{address}/aot/carts/{cartId}/checkout", null),
        HttpStatusCode.Accepted);

    // Validate returning ProblemDetails, reading the aggregate the checkout just changed
    await expectAsync("Checking out the cart twice", () => client.PostAsync($"{address}/aot/carts/{cartId}/checkout", null),
        HttpStatusCode.Conflict, "application/problem+json");

    var checkedOut = await client.GetAsync($"{address}/aot/carts/{cartId}");
    if (!(await checkedOut.Content.ReadAsStringAsync()).Contains("\"checkedOut\":true"))
    {
        failures.Add("The inline snapshot did not apply the checkout event.");
    }

    // The cascade ran through the durable local queue, and its handler's IMartenOp stored the [Entity] endpoint's document
    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
    HttpResponseMessage notice;
    do
    {
        notice = await client.GetAsync($"{address}/aot/notices/{cartId}");
        if (notice.StatusCode == HttpStatusCode.OK) break;
        await Task.Delay(100);
    } while (DateTimeOffset.UtcNow < deadline);

    if (notice.StatusCode != HttpStatusCode.OK)
    {
        failures.Add(
            $"The [Entity] endpoint never found the notice the durable local cascade's handler stores; last answer {(int)notice.StatusCode}.");
    }

    await expectAsync("An [Entity] that does not exist", () => client.GetAsync($"{address}/aot/notices/{Guid.NewGuid()}"),
        HttpStatusCode.NotFound);

    return failures;
}

static async Task<bool> waitForAgentAsync(IHost host, string scheme, TimeSpan timeout)
{
    var deadline = DateTimeOffset.UtcNow + timeout;
    while (DateTimeOffset.UtcNow < deadline)
    {
        if (host.RunningAgents().Any(x => x.Scheme == scheme)) return true;
        await Task.Delay(100);
    }

    return host.RunningAgents().Any(x => x.Scheme == scheme);
}

public record AotOrderPlaced(Guid Id);

public class AotOrder
{
    public Guid Id { get; set; }
}

public record AotPing(Guid Id);

public record RecordAotPing(Guid Id);

public static class AotMartenHandler
{
    // Returns the IMartenOp INTERFACE, not the concrete op: the variable type is what
    // SideEffectPolicy.findMethod reflects over, and an interface is the shape whose Execute metadata the
    // trimmer drops.
    public static IMartenOp Handle(RecordAotPing command)
    {
        return MartenOps.Store(new AotPing(command.Id));
    }
}

public static class AotMartenEndpoints
{
    // The reporting application's shape: (IResult, IStartStream?) from an HTTP endpoint (failure 1).
    [WolverinePost("/aot/orders/{id}")]
    public static (IResult, IStartStream?) PlaceOrder(Guid id)
        => (Results.Created($"/aot/orders/{id}", null), MartenOps.StartStream<AotOrder>(id, new AotOrderPlaced(id)));

    // IEndpointMetadataProvider return type (failure 2).
    [WolverineGet("/aot/pings/{id}")]
    public static Results<Ok<AotPing>, ProblemHttpResult> Ping(Guid id)
        => id == Guid.Empty ? TypedResults.Problem("empty id") : TypedResults.Ok(new AotPing(id));
}

// GH-6569. A cart: placed with a validated body, checked out through [WriteAggregate], read through [ReadAggregate]
// from an inline snapshot. The shapes of CritterStackSamples/NativeAotOrders
public record PlaceAotCart(string Customer, decimal Total);

public record AotCartPlaced(Guid CartId, string Customer, decimal Total);

public record AotCartCheckedOut(Guid CartId);

public class AotCart
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = "";
    public decimal Total { get; set; }
    public bool CheckedOut { get; set; }

    public static AotCart Create(AotCartPlaced placed) =>
        new() { Id = placed.CartId, Customer = placed.Customer, Total = placed.Total };

    public void Apply(AotCartCheckedOut _) => CheckedOut = true;
}

/// <summary>Cascaded from the checkout endpoint, handled on a durable local queue</summary>
public record NotifyAotCustomer(Guid CartId, string Customer);

public record AotShipmentNotice(Guid Id, string Customer);

public static class PlaceAotCartEndpoint
{
    public static IEnumerable<string> Validate(PlaceAotCart command)
    {
        if (string.IsNullOrWhiteSpace(command.Customer)) yield return "Customer is required";
        if (command.Total <= 0) yield return "Total must be more than zero";
    }

    [WolverinePost("/aot/carts")]
    public static (CreationResponse<Guid>, IStartStream) Post(PlaceAotCart command)
    {
        var id = Guid.NewGuid();
        return (new CreationResponse<Guid>($"/aot/carts/{id}", id),
            MartenOps.StartStream<AotCart>(id, new AotCartPlaced(id, command.Customer, command.Total)));
    }
}

public static class CheckoutAotCartEndpoint
{
    public static ProblemDetails Validate(AotCart cart) =>
        cart.CheckedOut
            ? new ProblemDetails { Status = 409, Detail = "The cart is already checked out" }
            : WolverineContinue.NoProblems;

    [WolverinePost("/aot/carts/{id}/checkout")]
    public static (AcceptResponse, Events, OutgoingMessages) Post([WriteAggregate] AotCart cart) =>
    (
        new AcceptResponse($"/aot/carts/{cart.Id}"),
        [new AotCartCheckedOut(cart.Id)],
        [new NotifyAotCustomer(cart.Id, cart.Customer)]
    );
}

public static class AotCartQueries
{
    [WolverineGet("/aot/carts/{id}")]
    public static AotCart Get([ReadAggregate] AotCart cart) => cart;

    [WolverineGet("/aot/notices/{id}")]
    public static AotShipmentNotice GetNotice([Entity] AotShipmentNotice notice) => notice;
}

public static class NotifyAotCustomerHandler
{
    public static IMartenOp Handle(NotifyAotCustomer message) =>
        MartenOps.Store(new AotShipmentNotice(message.CartId, message.Customer));
}

// One context for all three serializers: ASP.NET Core's, Marten's and Wolverine's. GH-6566 refuses to start this
// application if a type any of them is asked for is missing.
[JsonSerializable(typeof(AotOrderPlaced))]
[JsonSerializable(typeof(AotPing))]
[JsonSerializable(typeof(RecordAotPing))]
[JsonSerializable(typeof(PlaceAotCart))]
[JsonSerializable(typeof(AotCart))]
[JsonSerializable(typeof(AotCartPlaced))]
[JsonSerializable(typeof(AotCartCheckedOut))]
[JsonSerializable(typeof(NotifyAotCustomer))]
[JsonSerializable(typeof(AotShipmentNotice))]
// The shapes Wolverine.Http writes on its own: the ProblemDetails of a malformed body (with a long line number and
// byte position), of a Validate method (with a string[] of errors), and CreationResponse<Guid> / AcceptResponse.
// GH-6565 ships these in an internal context Wolverine.Http appends to the HTTP JSON options; once that is on main
// they can go, and the lane then proves that context instead.
[JsonSerializable(typeof(ProblemDetails))]
[JsonSerializable(typeof(long))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(CreationResponse<Guid>))]
[JsonSerializable(typeof(AcceptResponse))]
internal partial class AotMartenJsonContext : JsonSerializerContext;
