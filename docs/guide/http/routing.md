# Routing

::: warning
The route argument to method name matching is case-sensitive.
:::

Wolverine HTTP endpoints need to be decorated with one of the `[WolverineVerb("route")]` attributes
that expresses the routing argument path in standard ASP.Net Core syntax (i.e., the same as when using
MVC Core or Minimal API).

If a parameter argument to the HTTP handler method *exactly matches* a route argument, Wolverine will
treat that as a route argument and pass the route argument value at runtime from ASP.Net Core to your
handler method. To make that concrete, consider this simple case from the test suite:

<!-- snippet: sample_using_string_route_parameter -->
<a id='snippet-sample_using_string_route_parameter'></a>
```cs
[WolverineGet("/name/{name}")]
public static string SimpleStringRouteArgument(string name)
{
    return $"Name is {name}";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/TestEndpoints.cs#L30-L37' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_string_route_parameter' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

In the sample above, the `name` argument will be the value of the route argument
at runtime. Here's another example, but this time using a numeric value:

<!-- snippet: sample_using_numeric_route_parameter -->
<a id='snippet-sample_using_numeric_route_parameter'></a>
```cs
[WolverineGet("/age/{age}")]
public static string IntRouteArgument(int age)
{
    return $"Age is {age}";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/TestEndpoints.cs#L39-L46' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_numeric_route_parameter' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

The following code snippet from `WolverineFx.Http` itself shows the *native .NET* valid route
parameter types that are supported at this time:

<!-- snippet: sample_supported_route_parameter_types -->
<a id='snippet-sample_supported_route_parameter_types'></a>
```cs
public static readonly Dictionary<Type, string> TypeOutputs = new()
{
    { typeof(bool), "bool" },
    { typeof(byte), "byte" },
    { typeof(sbyte), "sbyte" },
    { typeof(char), "char" },
    { typeof(decimal), "decimal" },
    { typeof(float), "float" },
    { typeof(short), "short" },
    { typeof(int), "int" },
    { typeof(double), "double" },
    { typeof(long), "long" },
    { typeof(ushort), "ushort" },
    { typeof(uint), "uint" },
    { typeof(ulong), "ulong" },
    { typeof(Guid), typeof(Guid).FullName! },
    { typeof(DateTime), typeof(DateTime).FullName! },
    { typeof(DateTimeOffset), typeof(DateTimeOffset).FullName! },
    { typeof(DateOnly), typeof(DateOnly).FullName! }
};
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http/CodeGen/RouteHandling.cs#L17-L39' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_supported_route_parameter_types' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

::: warning
Wolverine will return a 404 status code if a route parameter cannot
be correctly parsed. So passing "ABC" into what is expected to be an
integer will result in a 404 response.
:::

## ISO Only DateOnly Values <Badge type="tip" text="7.3" />

<!-- Jeremy to review -->
By default, Wolverine reads a `DateOnly` route argument (and a `DateOnly` from the query string, a header or a form)
with `DateOnly.TryParse()` and the invariant culture. That is forgiving: `2026-12-01` binds, but so do
`12/01/2026` and `01 Dec 2026`, and `12/01/2026` is always read month first as December 1st. A client that
formats dates for its own culture, where `12/01/2026` means January 12th, gets the wrong date rather than an error.

To accept ISO 8601 dates (`yyyy-MM-dd`) and nothing else, turn on `ParseDateOnlyAsIsoOnly` when you map the
Wolverine endpoints:

<!-- snippet: sample_parse_date_only_as_iso_only -->
<a id='snippet-sample_parse_date_only_as_iso_only'></a>
```cs
app.MapWolverineEndpoints(opts =>
{
    // Read every DateOnly route, query string, header and form value as yyyy-MM-dd
    // with the invariant culture, and nothing else
    opts.ParseDateOnlyAsIsoOnly = true;

    // Only for this test host
    onlyTheseEndpoints(opts);
});
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/Wolverine.Http.Tests/iso_date_only_binding_6861.cs#L58-L70' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_parse_date_only_as_iso_only' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

<!-- Jeremy to review -->
The switch covers `DateOnly` and `DateOnly?` parameters, arrays and lists of `DateOnly`, the `DateOnly` members of
`[FromQuery]` and `[AsParameters]` types, and single-value wrappers such as
`public readonly record struct BookingDay(DateOnly Value)`. A value in any other format, including a date with a
time such as `2026-12-01T00:00:00`, is treated exactly like a value that cannot be parsed at all:

| Where the value comes from | What happens to a value that is not `yyyy-MM-dd` |
|----------------------------|--------------------------------------------------|
| Route                      | 404, as for any route value that does not parse  |
| Query string               | 400 with a `ProblemDetails` naming the parameter (see `RejectUnparseableQueryValues`) |
| Header                     | 400 with a `ProblemDetails` naming the header (see `RejectUnparseableHeaderValues`) |
| Form                       | The parameter's default value, as for any form value that does not parse |

A missing value still binds `null` or the parameter's default. The switch is off by default, so existing applications
keep the forgiving parsing. The OpenAPI description is the same either way: a `DateOnly` parameter is described as
`type: string, format: date`.

## Strong Typed Identifiers <Badge type="tip" text="5.0" />

Wolverine.HTTP can support any type as a route argument that implements a `TryParse()` method. At this point,
both the [Vogen](https://github.com/SteveDunn/Vogen) and [StronglyTypedId](https://github.com/andrewlock/StronglyTypedId) tools do this for you, and value types generated by these tools are 
legal route argument variables for Wolverine.HTTP now. 

As an example from the Wolverine tests, let's say you have an identity type like this sample that
uses StronglyTypedId:

<!-- snippet: sample_letter_id -->
<a id='snippet-sample_letter_id'></a>
```cs
[StronglyTypedId(Template.Guid)]
public readonly partial struct LetterId;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/StrongTypedIdentifiers.cs#L85-L89' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_letter_id' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

You can use the `LetterId` type as a route argument as this example shows:

<!-- snippet: sample_using_strong_typed_id_as_route_argument -->
<a id='snippet-sample_using_strong_typed_id_as_route_argument'></a>
```cs
[WolverineGet("/sti/aggregate/longhand/{id}")]
public static async ValueTask<StrongLetterAggregate> Handle2(LetterId id, IDocumentSession session) =>
    (await session.Events.FetchLatest<StrongLetterAggregate>(id.Value))!;

// This is an equivalent to the endpoint above 
[WolverineGet("/sti/aggregate/{id}")]
public static StrongLetterAggregate Handle(
    [ReadAggregate] StrongLetterAggregate aggregate) => aggregate;
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/Marten/StrongTypedIdentifiers.cs#L12-L22' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_strong_typed_id_as_route_argument' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Route Prefixes <Badge type="tip" text="5.14" />

Wolverine.HTTP supports route prefix groups to automatically prepend a common prefix to your endpoint routes. This is useful for API versioning, organizing endpoints under a common base path, or grouping related endpoints.

### Global Route Prefix

Use the `RoutePrefix` method on `WolverineHttpOptions` to set a prefix that applies to all Wolverine HTTP endpoints:

```cs
app.MapWolverineEndpoints(opts =>
{
    // All endpoints will be prefixed with /api
    // e.g., /orders becomes /api/orders
    opts.RoutePrefix("api");
});
```

### Namespace-Specific Prefix

You can target endpoints by their handler class namespace:

```cs
app.MapWolverineEndpoints(opts =>
{
    // Only endpoints in this namespace (and child namespaces)
    // will get the prefix
    opts.RoutePrefix("api/orders",
        forEndpointsInNamespace: "MyApp.Features.Orders");

    opts.RoutePrefix("api/customers",
        forEndpointsInNamespace: "MyApp.Features.Customers");
});
```

When multiple namespace prefixes could match (e.g., `MyApp` and `MyApp.Features`), the most specific (longest) matching namespace wins.

### `[RoutePrefix]` Attribute

You can also apply a prefix to all endpoints in a specific class using the `[RoutePrefix]` attribute:

```cs
[RoutePrefix("api/v2")]
public class OrderEndpoints
{
    // Route becomes /api/v2/orders
    [WolverineGet("/orders")]
    public string GetOrders() => "orders";

    // Route becomes /api/v2/orders/{id}
    [WolverineGet("/orders/{id}")]
    public string GetOrder(int id) => $"order {id}";
}
```

### Precedence

When multiple prefix sources are configured, the following precedence applies (most specific wins):

1. `[RoutePrefix]` attribute on the endpoint class
2. Namespace-specific prefix (most specific namespace match)
3. Global prefix

Only one prefix is applied per endpoint -- they do not stack.

## API Versioning

::: tip
Wolverine.HTTP has native API versioning support with `[ApiVersion]`, OpenAPI metadata, and `Deprecation` / `Sunset`
headers. See [HTTP API Versioning](/guide/http/versioning) for that.
:::

If all you need is a version segment in your URLs, you can also just use route prefixes. This approach is simple, explicit, and requires no additional packages:

```csharp
[RoutePrefix("/api/v1")]
public static class OrdersV1
{
    [WolverineGet("/orders")]
    public static OrderListResponse GetOrders() => /* ... */;
}

[RoutePrefix("/api/v2")]
public static class OrdersV2
{
    // V2 returns a different shape
    [WolverineGet("/orders")]
    public static OrderListResponseV2 GetOrders() => /* ... */;
}
```

You can also version by namespace:

```csharp
app.MapWolverineEndpoints(opts =>
{
    opts.RoutePrefix("api/v1", forEndpointsInNamespace: "MyApp.Endpoints.V1");
    opts.RoutePrefix("api/v2", forEndpointsInNamespace: "MyApp.Endpoints.V2");
});
```

This lets you organize versioned endpoints into separate namespaces and apply the version prefix automatically without any attributes on individual classes.

## Route Name

You can add a name to the ASP.Net route with this property that is on all of the route definition attributes:

<!-- snippet: sample_using_route_name -->
<a id='snippet-sample_using_route_name'></a>
```cs
[WolverinePost("/named/route", RouteName = "NamedRoute")]
public string Post()
{
    return "Hello";
}
```
<sup><a href='https://github.com/JasperFx/wolverine/blob/main/src/Http/WolverineWebApi/NamedRouteEndpoint.cs#L7-L14' title='Snippet source file'>snippet source</a> | <a href='#snippet-sample_using_route_name' title='Start of snippet'>anchor</a></sup>
<!-- endSnippet -->

## Special Characters in Routes <Badge type="tip" text="6.17" />

Wolverine generates a C# type for each HTTP endpoint, and it derives that type's name from the route
template. A route can legally contain characters that are valid in a URL path but not in a C# identifier
 -- for example a `$` used to mark an RPC-style action:

```csharp
[WolverinePut("/assets/$action")]
public static string TriggerAction() => "triggered";
```

Wolverine handles this for you: any character in the route that isn't a valid C# identifier character is
replaced with `_` when building the generated type name, so routes like `/assets/$action` "just work"
(earlier versions failed to compile with `CS1056: Unexpected character '$'`). Two routes that would
otherwise sanitize to the *same* type name (for example `/a$b` and `/a-b`) are automatically given a
short deterministic suffix so they stay unique.

### Overriding the generated type name

If you'd rather control the generated type name explicitly -- for a nicer name, or to disambiguate an
edge case yourself -- every route attribute exposes a `TypeName` property as an escape hatch:

```csharp
[WolverinePut("/assets/$action", TypeName = "TriggerAssetAction")]
public static string TriggerAction() => "triggered";
```

The value you supply is still sanitized to a valid identifier, so it can never produce code that fails to
compile.




