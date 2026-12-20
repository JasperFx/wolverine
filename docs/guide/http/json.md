# JSON Serialization

::: warning
WolverineFx.Http uses `System.Text.Json` by default for the HTTP endpoints,
with the JSON settings coming from the application's Minimal API configuration. Newtonsoft.Json is available
through a separate package, see [Using Newtonsoft.Json](#using-newtonsoft-json).
:::

::: tip
You can tell Wolverine to ignore all return values as the response body by decorating either the endpoint
method or the whole endpoint class with `[EmptyResponse]`
:::

As explained up above, the "request" type to a Wolverine endpoint is the first argument that is:

1. Concrete
2. Not one of the value types that Wolverine considers for route or query string values
3. *Not* marked with `[FromServices]` from ASP.Net Core

If a parameter like this exists, that will be the request type, and will come
at runtime from deserializing the HTTP request body as JSON.

Likewise, any resource type besides strings will be written to the HTTP response body
as serialized JSON.

In this sample endpoint, both the request and resource types are dealt with by
JSON serialization. Here's the test from the actual Wolverine codebase:

<!-- snippet: sample_post_json_happy_path -->
<a id='snippet-sample_post_json_happy_path'></a>
```cs
[Fact]
public async Task post_json_happy_path()
{
    // This test is using Alba to run an end to end HTTP request
    // and interrogate the results
    var response = await Scenario(x =>
    {
        x.Post.Json(new Question { One = 3, Two = 4 }).ToUrl("/question");
        x.WithRequestHeader("accept", "application/json");
    });

    var result = await response.ReadAsJsonAsync<ArithmeticResults>();

    result.Product.ShouldBe(12);
    result.Sum.ShouldBe(7);
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/posting_json.cs#L14-L32' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_post_json_happy_path' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Optional Request Bodies <Badge type="tip" text="6.49" />

A request body is optional when the parameter that receives it is nullable, exactly as in ASP.NET Core minimal
APIs. That is true of a top-level body parameter and of a nullable `[FromBody]` member of an `[AsParameters]`
type alike:

```cs
public static class OptionalBodyEndpoint
{
    // A request with no body binds null and the endpoint runs
    [WolverinePost("/api/optional-body")]
    public static string Post(Payload? body)
        => body is null ? "no-body" : $"body:{body.Name}";
}
```

OpenAPI reports the request body as not required. A non-nullable body parameter stays required, and a request
without a body gets a 422 (a 400 before 7.2, see [unreadable request bodies](#unreadable-request-bodies)).

A required body sent as the JSON literal `null` gets the same 422 with ProblemDetails, as it would get a refusal from a
minimal API or an MVC controller. That is `WolverineHttpOptions.RejectNullRequestBodies`, true by default from Wolverine 7.0. Set
it to false in `MapWolverineEndpoints()`, or call `RestoreV6Defaults()`, to run the endpoint with a null body as 6.x
did. A body declared where nullable reference types are disabled binds null in either mode, because Wolverine can't
tell whether it may be null.

An optional body that binds null, whether the request had none or sent JSON `null`, skips the FluentValidation and <!-- Jeremy to review -->
Data Annotations [validation middleware](./validation), so the endpoint runs with the null body instead of failing with
a 500. A body that is there is still validated. <Badge type="tip" text="7.0" />

Wolverine decides whether a request *has* a body the way minimal APIs do, by asking the server
(`IHttpRequestBodyDetectionFeature.CanHaveBody`) rather than by looking for a `Content-Length` header, so a body
sent with `Transfer-Encoding: chunked`, from an `HttpClient` `StreamContent` of unknown length, or over HTTP/2
without a `content-length` header, is bound rather than mistaken for a missing one. The flip side is the same as
in minimal APIs: when the server says the request can have a body and there is nothing in it, for instance a
chunked request with zero bytes, that is an *empty* body, not a missing one, and it is answered with a 422
rather than bound as null. `Content-Length: 0` is always a missing body.

That last point matters in tests. An Alba scenario always reports that the request can have a body, so a scenario
that posts nothing at all to an optional-body endpoint gets a 422, where a minimal API answers 400. Send
the no-body case with an explicit `Content-Length: 0`, which is what `HttpClient` sends for a bodiless POST:

```cs
await host.Scenario(x =>
{
    x.Post.Url("/api/optional-body");
    x.ConfigureHttpContext(c => c.Request.ContentLength = 0);
    x.StatusCodeShouldBe(200);
});
```

## Unreadable Request Bodies <Badge type="tip" text="7.2" />

A JSON request body that cannot be read as the endpoint's request type is answered with **422 Unprocessable Entity**
and a ProblemDetails body. That covers a malformed body, an empty one, a wrong-typed one such as `"abc"` for a `decimal`
member, and the JSON literal `null` for a required body. A malformed or wrong-typed body's problem is titled
`Invalid JSON format` and carries the `lineNumber` and `bytePositionInLine` the parser stopped at, and the JSON
`path` it was reading, even when a custom `JsonConverter` throws a `JsonException` with its own message:

```json
{
  "type": "https://httpstatuses.com/422",
  "title": "Invalid JSON format",
  "status": 422,
  "detail": "The JSON value could not be converted to PlaceOrder. Path: $.total | LineNumber: 0 | BytePositionInLine: 31.",
  "instance": "/orders",
  "lineNumber": 0,
  "bytePositionInLine": 31,
  "path": "$.total"
}
```

`ProblemDetailsConstants` holds the titles and extension names of the problems Wolverine writes for a request it
cannot bind, for an application that maps them to its own error shape.

The OpenAPI description of every endpoint that reads a JSON body lists that 422 as `application/problem+json`, unless
the endpoint already declares a 422 itself. The same holds in a Native AOT application; see
[source generated JSON](/guide/aot).

Before 7.2 all of these answered 400, which made a body the server could not read look the same to a client as a
business rule refusing the request. Those other refusals are unchanged:

- A query string, header or route value that cannot be parsed is still a 400.
- A `Validate` method, a validator or any other middleware that refuses the request with ProblemDetails is still a
  400, unless it sets another status.
- A body the server itself refused before any JSON was read, such as one over the size limit or a malformed chunk,
  keeps the status the server gave it.

An unreadable body is the client's error, not the server's, so from 7.2 it is logged at `Debug`, with the exception,
under the request type's logging category (`ILogger<T>` for the body type `T`). It used to be logged at `Error` on
every bad request. Turn `Debug` on for that category to see why a request was refused. A failure on the server's side while reading the
body, such as a custom converter that throws something other than a `JsonException`, still answers 500 and is still
logged at `Error`.

To answer 400 again, set the status in `MapWolverineEndpoints()`. `RestoreV6Defaults()` sets it back to 400 as well, and
an explicit setting wins over both:

```csharp
app.MapWolverineEndpoints(opts =>
{
    opts.InvalidRequestBodyStatusCode = 400;
});
```

## Configuring System.Text.Json

Wolverine depends on the value of the `IOptions<Microsoft.AspNetCore.Http.Json.JsonOptions>` value registered in your application container for System.Text.Json
configuration. 

But, because there are multiple `JsonOption` types in the AspNetCore world and it's way too easy to pick the wrong one
and get confused and angry about why your configuration isn't impacting Wolverine, there's this extension method helper
that will do the right thing behind the scenes:

<!-- snippet: sample_configuring_stj_for_wolverine -->
<a id='snippet-sample_configuring_stj_for_wolverine'></a>
```cs
var builder = WebApplication.CreateBuilder();

builder.Host.UseWolverine();

builder.Services.ConfigureSystemTextJsonForWolverineOrMinimalApi(o =>
{
    // Do whatever you want here to customize the JSON
    // serialization
    o.SerializerOptions.WriteIndented = true;
});

var app = builder.Build();

app.MapWolverineEndpoints();

return await app.RunJasperFxCommands(args);
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/Samples/ConfiguringJson.cs#L10-L28' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_configuring_stj_for_wolverine' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Using Newtonsoft.Json

::: tip
Newtonsoft.Json is still much more battle hardened than System.Text.Json, and you may need
to drop back to Newtonsoft.Json for various scenarios. This feature was added specifically
at the request of F# developers.
:::

::: tip
As of **Wolverine 6.0**, Newtonsoft.Json support for Wolverine.Http lives in a separate `WolverineFx.Http.Newtonsoft` NuGet package. The core `WolverineFx.Http` package no longer depends on Newtonsoft.Json; install `WolverineFx.Http.Newtonsoft` alongside it to opt in. This mirrors the symmetric core extraction in `WolverineFx.Newtonsoft` (see [the migration guide](/guide/migration.html#wolverine-http-newtonsoft-moved-to-wolverinefx-http-newtonsoft-package-breaking)).
:::

To install:

```bash
dotnet add package WolverineFx.Http.Newtonsoft
```

The `WolverineFx.Http.Newtonsoft` package provides the same `UseNewtonsoftJsonForSerialization`
API as Wolverine 5.x, now exposed as an extension method on `WolverineHttpOptions`. Add the
`using Wolverine.Http.Newtonsoft;` directive to bring the extensions into scope, and register
the package's services on the `IServiceCollection` alongside `AddWolverineHttp()`:

<!-- snippet: sample_use_newtonsoft_for_http_serialization -->
<a id='snippet-sample_use_newtonsoft_for_http_serialization'></a>
```cs
var builder = WebApplication.CreateBuilder([]);
builder.Services.AddScoped<IUserService, UserService>();

builder.Services.AddMarten(Servers.PostgresConnectionString)
    .IntegrateWithWolverine();

builder.Host.UseWolverine(opts =>
{
    opts.Discovery.IncludeAssembly(GetType().Assembly);
});

builder.Services.AddWolverineHttp();
// As of Wolverine 6.0, Newtonsoft.Json HTTP support lives in the
// separate WolverineFx.Http.Newtonsoft package — register its
// services here, then opt in via UseNewtonsoftJsonForSerialization()
// below.
builder.Services.AddWolverineHttpNewtonsoft();

await using var host = await AlbaHost.For(builder, app =>
{
    app.MapWolverineEndpoints(opts =>
    {
        // Opt into using Newtonsoft.Json for JSON serialization just with Wolverine.HTTP routes
        // Configuring the JSON serialization is optional. This extension method comes from
        // the WolverineFx.Http.Newtonsoft package (using Wolverine.Http.Newtonsoft;).
        opts.UseNewtonsoftJsonForSerialization(settings => settings.TypeNameHandling = TypeNameHandling.All);
    });
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/using_newtonsoft_for_serialization.cs#L19-L49' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_use_newtonsoft_for_http_serialization' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->
