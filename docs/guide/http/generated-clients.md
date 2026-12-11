# Generated Clients <Badge type="tip" text="7.0" />

<!-- Jeremy to review -->

Wolverine.HTTP does not ship a typed client of its own. It doesn't need to: a Wolverine.HTTP application describes
itself with an OpenAPI document, and .NET already has maintained client generators that work from that document --
[Kiota](https://learn.microsoft.com/openapi/kiota/), [NSwag](https://github.com/RicoSuter/NSwag) and
[Refitter](https://github.com/christianhelle/refitter) for [Refit](https://github.com/reactiveui/refit). This page walks
through Kiota against a sample application, with every endpoint shape Wolverine.HTTP 7.0 adds, including an endpoint
that returns a [C# union](./endpoints#returning-a-union).

::: tip
For calls from one Wolverine application to another, remember that you have more options than HTTP: Wolverine's
[messaging](/guide/messaging/introduction) and [gRPC](/guide/grpc/) support both work between services without a
generated client.
:::

The code on this page is from `src/Samples/GeneratedClientSample` in the Wolverine repository:

* `OrdersApi`, a Wolverine.HTTP application. To keep the sample free of any database, it uses Wolverine's in-memory
  prototyping store
* `OrdersApi.Client`, the Kiota client generated from `OrdersApi`'s OpenAPI document, plus the document itself
* `OrdersApi.Tests`, which calls `OrdersApi` through the generated client in an [Alba](./integration-testing) host

## The OpenAPI Document

<!-- Jeremy to review -->

The generated client is only as good as the OpenAPI document, so start there. Wolverine.HTTP endpoints show up in
ASP.NET Core's own OpenAPI support with `AddOpenApi()`. The JSON serializer options shape the document as well, because
the document describes JSON the way those options write it:

<!-- snippet: sample_generated_client_openapi_setup -->
<a id='snippet-sample_generated_client_openapi_setup'></a>
```cs
// The OpenAPI document Kiota (or NSwag, or Refit's generator) builds the client from
builder.Services.AddOpenApi();

// The OpenAPI document describes JSON the way these options write it, so they shape the generated client too
builder.Services.ConfigureSystemTextJsonForWolverineOrMinimalApi(o =>
{
    // Enums by name, so the document lists their values and the client gets an enum instead of an int
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());

    // ASP.NET Core's web defaults also read numbers from JSON strings, which the document describes as
    // "integer or string". Strict number handling describes them as plain numbers
    o.SerializerOptions.NumberHandling = JsonNumberHandling.Strict;
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi/Program.cs#L10-L24' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_openapi_setup' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Without the enum converter, an enum is described as a bare `integer` and the generated client gets an `int`. Without
strict number handling, ASP.NET Core's web defaults also read numbers out of JSON strings, and every number is described
as "integer or string".

<!-- Jeremy to review -->

Each operation's `operationId` comes from its endpoint method (`Search`, or `PlaceOrderEndpoint_Post` where the method
name alone is only a verb), and its tag from the endpoint class (`PlaceOrderEndpoint`); see
[operation ids](./metadata#operation-id). An operation has no summary or description unless the endpoint gives it one.
`OrdersApi` gives them with XML comments on the endpoint methods, which ASP.NET Core's OpenAPI support reads when the
project generates its documentation file:

```xml
<GenerateDocumentationFile>true</GenerateDocumentationFile>
```

The `<summary>` becomes the operation's summary, and Kiota writes it as the comment of the generated method.

To write the document to a file, use Wolverine's `openapi` command. It builds the application's host but never starts
it, so it needs no database or message broker:

```bash
dotnet run -- openapi --output openapi.json
```

On .NET 11, ASP.NET Core writes an OpenAPI 3.2 document, and on .NET 10 a 3.1 document. Kiota reads both.

## Generating a Kiota Client

<!-- Jeremy to review -->

Kiota is a .NET tool. In the Wolverine repository it is a local tool, pinned in `.config/dotnet-tools.json`:

```bash
dotnet tool install microsoft.openapi.kiota --local
```

The sample's `generate-client.sh` writes the document and then generates the client from it:

<!-- snippet: sample_generate_the_kiota_client -->
<a id='snippet-sample_generate_the_kiota_client'></a>
```sh
# The OpenAPI document, from Wolverine.Http's "openapi" command. The host is never started
ASPNETCORE_ENVIRONMENT=Development dotnet run --project OrdersApi -f net11.0 --no-launch-profile -- \
    openapi --output "$here/OrdersApi.Client/openapi.json"

# The client, from the document
cd OrdersApi.Client
dotnet kiota generate \
    --language CSharp \
    --openapi openapi.json \
    --class-name OrdersClient \
    --namespace-name OrdersApi.Client \
    --output Generated \
    --exclude-backward-compatible \
    --clean-output
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/generate-client.sh#L17-L32' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generate_the_kiota_client' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The client project only needs the `Microsoft.Kiota.Bundle` package. Commit the document beside the generated code, so a
change to either shows up in review. `OrdersApi.Tests` also compares the committed document with the one the application
describes now, so a test fails when an endpoint changed and nobody regenerated the client.

## Creating the Client

<!-- Jeremy to review -->

The generated `OrdersClient` sends its requests through a request adapter wrapped around an `HttpClient`:

<!-- snippet: sample_creating_the_generated_client -->
<a id='snippet-sample_creating_the_generated_client'></a>
```cs
public static OrdersClient Create(HttpClient httpClient)
{
    // The request adapter does the HTTP work for every request builder of the generated client. This API has
    // no authentication; for one that does, pass an IAuthenticationProvider instead
    var adapter = new DefaultRequestAdapter(new AnonymousAuthenticationProvider(), httpClient: httpClient)
    {
        // The OpenAPI document names no server, so the base address comes from here
        BaseUrl = httpClient.BaseAddress?.ToString().TrimEnd('/')
    };

    return new OrdersClient(adapter);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Client/OrdersClientFactory.cs#L8-L21' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_creating_the_generated_client' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The OpenAPI document does not name a server, so the base address comes from the `HttpClient` (Kiota warns about that
when it generates the client, which is fine). In a test, the `HttpClient` can come from an Alba host, so the generated
client runs against the application in memory:

<!-- snippet: sample_generated_client_against_alba -->
<a id='snippet-sample_generated_client_against_alba'></a>
```cs
// The generated client sends its requests through the Alba host's in-memory TestServer
Client = OrdersClientFactory.Create(Host.Server.CreateClient());
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/OrdersApiFixture.cs#L19-L22' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_against_alba' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Calling Endpoints

<!-- Jeremy to review -->

Kiota builds the client from the routes: `/orders/{id}/ship` is `client.Orders[id].Ship`, and each HTTP method is an
async method on the request builder. A `CreationResponse<T>` comes back as its own model with the `Url` and the value:

<!-- snippet: sample_generated_client_post_and_get -->
<a id='snippet-sample_generated_client_post_and_get'></a>
```cs
// POST /orders answers 201 with the new order in a CreationResponse
var created = await _client.Orders.PostAsync(new PlaceOrder
{
    Customer = "Han",
    Total = 125.50,
    DeliverBy = new Date(2027, 1, 15)
}, cancellationToken: cancellation);

created!.Url.ShouldBe($"/orders/{created.Value!.Id}");

// GET /orders/{id}: the route parameter is an indexer on the request builder
var order = await _client.Orders[created.Value.Id!.Value].GetAsync(cancellationToken: cancellation);

order!.Customer.ShouldBe("Han");
order.Status.ShouldBe(OrderStatus.Pending);
order.DeliverBy.ShouldBe(new Date(2027, 1, 15));
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/calling_orders_api_with_the_generated_client.cs#L31-L48' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_post_and_get' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Every response the OpenAPI document describes with a body for a 4xx or 5xx status code becomes a typed exception. A
`ProblemDetails` from a `Validate` method is one of those:

<!-- snippet: sample_generated_client_problem_details -->
<a id='snippet-sample_generated_client_problem_details'></a>
```cs
// The 400 ProblemDetails response is in the OpenAPI document, so the client throws it as a typed exception
var problem = await Should.ThrowAsync<ProblemDetails>(() =>
    _client.Orders.PostAsync(new PlaceOrder { Customer = "", Total = 10 }, cancellationToken: cancellation));

problem.ResponseStatusCode.ShouldBe(400);
problem.Status.ShouldBe(400);
problem.Detail.ShouldBe("An order needs a customer");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/calling_orders_api_with_the_generated_client.cs#L54-L62' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_problem_details' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

A response without a body, like the empty 404 for a missing `[Entity]`, is Kiota's `ApiException` with the status code:

<!-- snippet: sample_generated_client_missing_entity -->
<a id='snippet-sample_generated_client_missing_entity'></a>
```cs
// An empty 404 has no body to read, so it is Kiota's ApiException with the status code
var missing = await Should.ThrowAsync<ApiException>(() =>
    _client.Orders[Guid.NewGuid()].GetAsync(cancellationToken: cancellation));

missing.ResponseStatusCode.ShouldBe(404);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/calling_orders_api_with_the_generated_client.cs#L68-L74' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_missing_entity' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

Query string parameters, with their types (the enum included, given the JSON options above), are members of the
request configuration:

<!-- snippet: sample_generated_client_query_parameters -->
<a id='snippet-sample_generated_client_query_parameters'></a>
```cs
// The query string parameters are typed members of the request configuration
var orders = await _client.Orders.GetAsync(x =>
{
    x.QueryParameters.Customer = customer;
    x.QueryParameters.Status = OrderStatus.Pending;
    x.QueryParameters.Limit = 10;
}, cancellation);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/calling_orders_api_with_the_generated_client.cs#L85-L93' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_query_parameters' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Conditional Requests

Kiota does not generate header parameters, so the `If-None-Match` and `If-Match` headers of
[conditional requests](./conditional-requests) are set on the request configuration. A `304 Not Modified` comes back as
`null`:

<!-- snippet: sample_generated_client_if_none_match -->
<a id='snippet-sample_generated_client_if_none_match'></a>
```cs
// [ConditionalRequest] on the GET endpoint: a matching If-None-Match is a 304 with no body, which the
// client returns as null. Header parameters are set on the request configuration
var unchanged = await _client.Orders[order.Id!.Value].GetAsync(x =>
{
    x.Headers.Add("If-None-Match", $"\"{order.Version}\"");
}, cancellation);

unchanged.ShouldBeNull();
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/calling_orders_api_with_the_generated_client.cs#L104-L113' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_if_none_match' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### PATCH

A [`MergePatch<T>`](./patch) request body is described as `T`, so the client takes a `T`. Kiota only writes the members
that are set, which is exactly a merge patch. Sending an explicit `null` to clear a member needs Kiota's backing store
(`--backing-store`).

The `412` and `428` responses are described as `ProblemDetails`. `ApplyToOrProblem()` answers `422`, which Wolverine
cannot see in the endpoint's signature ([GH-6292](https://github.com/JasperFx/wolverine/issues/6292)), so describe it
yourself or the client reads it as a bare `ApiException`:

<!-- snippet: sample_generated_client_patch_endpoint -->
<a id='snippet-sample_generated_client_patch_endpoint'></a>
```cs
public static class PatchOrderEndpoint
{
    // A patch that cannot be applied is a 422 ProblemDetails
    public static ProblemDetails Validate(MergePatch<Order> patch, [Entity] Order order)
        => patch.ApplyToOrProblem(order);

    // If-Match is required (428 without it), and a stale one is a 412
    /// <summary>Changes an order with a JSON Merge Patch</summary>
    [ConditionalRequest(RequireIfMatch = true)]
    [WolverinePatch("/orders/{id}")]
    // Describes the 422 of ApplyToOrProblem(), so the generated client reads it as a ProblemDetails
    [ProducesResponseType<ProblemDetails>(422, "application/problem+json")]
    public static (Order, IStorageAction<Order>) Patch(MergePatch<Order> patch, [Entity] Order order)
    {
        order.Version++;
        return (order, Storage.Update(order));
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi/OrderEndpoints.cs#L65-L84' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_patch_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_generated_client_patch -->
<a id='snippet-sample_generated_client_patch'></a>
```cs
// The merge patch body is described as an Order, and the client sends only the members that are set
var patch = new Order { Notes = "Leave it with the droids" };

// RequireIfMatch = true: no If-Match is a 428 ProblemDetails
var required = await Should.ThrowAsync<ProblemDetails>(() =>
    item.PatchAsync(patch, cancellationToken: cancellation));
required.ResponseStatusCode.ShouldBe(428);

// A stale version is a 412 ProblemDetails
var stale = await Should.ThrowAsync<ProblemDetails>(() =>
    item.PatchAsync(patch, x => x.Headers.Add("If-Match", "\"99\""), cancellation));
stale.ResponseStatusCode.ShouldBe(412);

// The current version lets the patch through
var patched = await item.PatchAsync(patch, x => x.Headers.Add("If-Match", $"\"{order.Version}\""),
    cancellation);

patched!.Notes.ShouldBe("Leave it with the droids");
patched.Customer.ShouldBe("Luke");
patched.Version.ShouldBe(order.Version + 1);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/calling_orders_api_with_the_generated_client.cs#L122-L143' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_patch' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

### Raw Bodies and Streams

A [raw body](./raw-body) endpoint with `[AcceptsContentType]` is a `Stream` parameter sent with that content type, and a
[streamed response](./streaming#streaming-an-iasyncenumerable) is a `Stream` to read. Kiota does not deserialize
newline delimited JSON, so read the lines yourself:

<!-- snippet: sample_generated_client_raw_body -->
<a id='snippet-sample_generated_client_raw_body'></a>
```cs
// A [RawBody] byte[] endpoint taking application/pdf is a Stream parameter in the client
using var pdf = new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7 a receipt"));
var stored = await _client.Orders[order.Id!.Value].Receipt.PutAsync(pdf, cancellationToken: cancellation);

stored!.Length.ShouldBe(18);
stored.ContentType.ShouldBe("application/pdf");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/calling_orders_api_with_the_generated_client.cs#L165-L172' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_raw_body' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_generated_client_streamed_response -->
<a id='snippet-sample_generated_client_streamed_response'></a>
```cs
// A [StreamResponse] endpoint writes newline delimited JSON, which the client hands back as a Stream
await using var stream = await _client.Orders.Feed.GetAsync(cancellationToken: cancellation);
using var reader = new StreamReader(stream!);

var customers = new List<string>();
while (await reader.ReadLineAsync(cancellation) is { } line)
{
    if (line.Length == 0) continue;
    using var json = JsonDocument.Parse(line);
    customers.Add(json.RootElement.GetProperty("customer").GetString()!);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/calling_orders_api_with_the_generated_client.cs#L181-L193' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_streamed_response' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Union Responses

<!-- Jeremy to review -->

::: info
This needs .NET 11 and C# 15 on the server. The generated client is plain HTTP and builds for any framework.
:::

An endpoint that returns a [C# union](./endpoints#returning-a-union) describes every case as a response of its own,
with its own status code and schema:

<!-- snippet: sample_generated_client_union_cases -->
<a id='snippet-sample_generated_client_union_cases'></a>
```cs
// 200, as nothing says otherwise
public record OrderShipped(Guid OrderId, DateTimeOffset ShippedAt);

[ProducesResponseType(404)]
public record OrderNotFound(Guid OrderId, string Reason);

[ProducesResponseType(409)]
public record OrderAlreadyShipped(Guid OrderId, OrderStatus Status);

public union ShipOutcome(OrderShipped, OrderNotFound, OrderAlreadyShipped);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi/ShipOrderEndpoint.cs#L8-L19' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_union_cases' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- snippet: sample_generated_client_union_endpoint -->
<a id='snippet-sample_generated_client_union_endpoint'></a>
```cs
/// <summary>Ships an order</summary>
[WolverinePost("/orders/{id}/ship")]
public static (ShipOutcome, IStorageAction<Order>) Post(Guid id, [Entity(Required = false)] Order? order)
{
    if (order == null)
    {
        return (new OrderNotFound(id, $"There is no order {id}"), Storage.Nothing<Order>());
    }

    if (order.Status != OrderStatus.Pending)
    {
        return (new OrderAlreadyShipped(id, order.Status), Storage.Nothing<Order>());
    }

    order.Status = OrderStatus.Shipped;
    order.Version++;
    return (new OrderShipped(id, DateTimeOffset.UtcNow), Storage.Update(order));
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi/ShipOrderEndpoint.cs#L23-L42' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_union_endpoint' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the generated client, the 2xx case is the return value, and every other case is an exception type of its own,
deriving from Kiota's `ApiException`:

<!-- snippet: sample_generated_client_union_cases_in_the_client -->
<a id='snippet-sample_generated_client_union_cases_in_the_client'></a>
```cs
// 200: the OrderShipped case is the return value
var shipped = await _client.Orders[id].Ship.PostAsync(cancellationToken: cancellation);
shipped!.OrderId.ShouldBe(id);

// 409: the OrderAlreadyShipped case is thrown as the client's OrderAlreadyShipped exception
var conflict = await Should.ThrowAsync<OrderAlreadyShipped>(() =>
    _client.Orders[id].Ship.PostAsync(cancellationToken: cancellation));
conflict.ResponseStatusCode.ShouldBe(409);
conflict.Status.ShouldBe(OrderStatus.Shipped);

// 404: the OrderNotFound case is thrown as the client's OrderNotFound exception
var unknown = Guid.NewGuid();
var missing = await Should.ThrowAsync<OrderNotFound>(() =>
    _client.Orders[unknown].Ship.PostAsync(cancellationToken: cancellation));
missing.ResponseStatusCode.ShouldBe(404);
missing.Reason.ShouldBe($"There is no order {unknown}");
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/union_responses_in_the_generated_client.cs#L29-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_union_cases_in_the_client' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

So a caller handles the cases with `catch` blocks rather than a `switch`:

<!-- snippet: sample_generated_client_union_switch -->
<a id='snippet-sample_generated_client_union_switch'></a>
```cs
public static async Task<string> ShipAsync(OrdersClient client, Guid id, CancellationToken cancellation)
{
    try
    {
        var shipped = await client.Orders[id].Ship.PostAsync(cancellationToken: cancellation);
        return $"Shipped at {shipped!.ShippedAt}";
    }
    catch (OrderAlreadyShipped conflict)
    {
        return $"Already {conflict.Status}";
    }
    catch (OrderNotFound missing)
    {
        return missing.Reason!;
    }
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Samples/GeneratedClientSample/OrdersApi.Tests/union_responses_in_the_generated_client.cs#L68-L85' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_generated_client_union_switch' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: tip
Because the error cases derive from `Exception`, a case member named `Message` clashes with `Exception.Message`, and
Kiota renames it `MessageEscaped`. Name it something else, as `OrderNotFound.Reason` does here.
:::

## What Shapes the Generated Client

<!-- Jeremy to review -->

Running a generator over the document is a good test of the document. These are the things that showed up with Kiota:

| In the document | In the generated client | What to do |
|-----------------|-------------------------|------------|
| An enum without `JsonStringEnumConverter` is an `integer` with no values | `int?` | Add the converter, as above |
| ASP.NET Core's web defaults describe numbers as `integer` or `string` | Kiota picks the number; other generators may not | `JsonNumberHandling.Strict` |
| `decimal` is described as a `double` (ASP.NET Core) | `double?` | Nothing yet; be aware of it for money |
| Every member is optional and nullable | Every property is nullable | Kiota's choice; check for `null` |
| No `servers` entry | The base URL is unset | Set it on the request adapter |
| Header parameters (`If-Match`, `If-None-Match`) | Not generated | Set the headers on the request configuration |
| No `summary` or `description` unless the endpoint has one (before 7.0, the generated code file name, `POST_orders`) | No method comment | XML comments on the endpoint method, as in this sample, or `Summary` on the route attribute. See [operation ids](./metadata#operation-id) |
| A `ProblemDetails` from `Validate` is described as `400` unless the method declares another status (Wolverine declares a patch's 422 and a conditional write's 412 and 428 for you) | An undeclared status is a bare `ApiException` | `[ProducesResponseType<ProblemDetails>(...)]` on the `Validate` method. See [ProblemDetails](./problemdetails) |
| A stream is described with the 3.2 `itemSchema`, the type of one item (in 3.1, `schema`, which reads as the whole body) | A `Stream` (Kiota reads no sequences either way) | Read the lines yourself, as above. See [streaming](./streaming#streaming-an-iasyncenumerable) |

## NSwag and Refit

<!-- Jeremy to review -->

The same document works with the other generators:

* **NSwag** generates one client class (or one per tag) from the document, with the
  `nswag openapi2csclient` command, NSwag Studio, or the `NSwag.ApiDescription.Client` MSBuild integration. Documented
  error responses become `ApiException<T>`, so a `ProblemDetails` response is `ApiException<ProblemDetails>`.
* **Refitter** generates [Refit](https://github.com/reactiveui/refit) interfaces from the document, for Refit's own
  `HttpClient` plumbing.

Both name the client methods after each operation's `operationId`. <!-- Jeremy to review --> From Wolverine 7.0 that
comes from the endpoint method: `Search` for `SearchOrdersEndpoint.Search()`, and `PlaceOrderEndpoint_Post` where the
method name is only a verb, so NSwag generates `PlaceOrderEndpoint_PostAsync()` where 6.x's document gave it
`POST_ordersAsync()`. For a name of your own, give the endpoint an explicit one, such as
`[WolverinePost("/orders", OperationId = "PlaceOrder")]`. See [operation ids](./metadata#operation-id).
