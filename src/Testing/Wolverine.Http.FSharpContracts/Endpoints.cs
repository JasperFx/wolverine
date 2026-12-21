using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.WebUtilities;
using Wolverine;
using Wolverine.Attributes;

namespace Wolverine.Http.FSharpContracts;

/// <summary>The JSON body bound by <see cref="ThingEndpoints.Create" />.</summary>
public record CreateThing(string Name);

/// <summary>The JSON result returned by <see cref="ThingEndpoints.Create" />.</summary>
public record ThingCreated(string Name);

/// <summary>Complex query string type exercising <c>QueryStringBindingFrame</c>.</summary>
public record ThingFilter(string? Name, int MaxResults);

// GH-4978: hand-written single-value wrappers with no TryParse of their own
public readonly record struct ThingId(Guid Value);

public readonly record struct ThingCode(string Value);

/// <summary>
///     A closed generic query value with its own <c>TryParse</c>: F# has to name it <c>Labeled&lt;T&gt;</c>, not by
///     its CLR full name with the arity and assembly-qualified type arguments.
/// </summary>
public readonly struct Labeled<T>
{
    public Labeled(string text) => Text = text;

    public string Text { get; }

    public static bool TryParse(string? value, IFormatProvider? provider, out Labeled<T> result)
    {
        result = new Labeled<T>(value ?? string.Empty);
        return !string.IsNullOrEmpty(value);
    }
}

/// <summary>
///     The "smallest viable" Wolverine.Http endpoints for the F# code-generation audit
///     (issue GH-2969, Phase C): a GET returning a string and a POST binding a JSON body and
///     returning a JSON result. The driver renders each endpoint's real <c>HttpChain</c> to F#, and
///     the fixture compiles the generated <c>HttpHandler</c> adapters against these public types.
/// </summary>
public class ThingEndpoints
{
    [WolverineGet("/fsharp/hello")]
    public string Hello()
    {
        return "hello from F#";
    }

    [WolverinePost("/fsharp/things")]
    public ThingCreated Create(CreateThing command)
    {
        return new ThingCreated(command.Name);
    }

    // Route-value binding: {id} is bound from the route. {count} is a typed (int) route value.
    [WolverineGet("/fsharp/things/{id}")]
    public string GetById(string id)
    {
        return $"thing {id}";
    }

    [WolverineGet("/fsharp/things/{id}/items/{count}")]
    public string GetItems(string id, int count)
    {
        return $"{count} items for {id}";
    }

    // Query-string binding: q has no matching route token, so it binds from the query string.
    // GH-4978: a single-value wrapper bound from a route value and from a query string value
    [WolverineGet("/fsharp/things/by-id/{id}")]
    public string GetByThingId(ThingId id) => id.Value.ToString();

    [WolverineGet("/fsharp/things/by-code")]
    public string GetByThingCode(ThingCode code) => code.Value;

    [WolverineGet("/fsharp/search")]
    public string Search(string q)
    {
        return $"searching {q}";
    }

    // Typed query-string binding: page is an int bound from the query string (default when absent/unparseable).
    [WolverineGet("/fsharp/paged")]
    public string Paged(int page)
    {
        return $"page {page}";
    }

    // IResult return: a terminal IResult endpoint. The handler's IResult is executed directly as the
    // returned Task (ReturnFromLastNode); combined with a route value it exercises the AsyncMode-aware
    // abort (a missing route value yields Task.CompletedTask, not unit).
    [WolverineGet("/fsharp/result/{id}")]
    public IResult GetResult(string id)
    {
        return string.IsNullOrEmpty(id) ? Results.NotFound() : Results.Ok($"thing {id}");
    }

    // Void (204) return: exercises WriteEmptyBodyStatusCode.GenerateFSharpCode.
    [WolverineDelete("/fsharp/things/{id}")]
    public void Delete(string id) { }

    // IMessageBus parameter: exercises UseMessageBusFrame and CreateMessageContextWithMaybeTenantFrame.
    [WolverinePost("/fsharp/publish")]
    public ThingCreated Publish(CreateThing command, IMessageBus bus)
    {
        return new ThingCreated(command.Name);
    }

    // Complex [FromQuery] type: exercises QueryStringBindingFrame.
    [WolverineGet("/fsharp/filter")]
    public ThingCreated Filter([FromQuery] ThingFilter filter)
    {
        return new ThingCreated(filter.Name ?? "");
    }

    // A MultipartReader parameter: exercises ReadMultipartBody. See GH-4680.
    [WolverinePost("/fsharp/upload")]
    public static async Task<ThingCreated> Upload(MultipartReader reader)
    {
        var section = await reader.ReadNextSectionAsync();
        return new ThingCreated(section?.ContentType ?? "");
    }

    // GH-4742. [DeduplicatedWithResponse] weaves in all six DeduplicatedResponseFrames: the request
    // buffering, the scoped key, the fingerprint, the claim (with its short-circuit when the claim is
    // lost), the try/finally that releases an unanswered claim, and the record of the response. Tenant is
    // in the scope so the frame's tenant-id dependency is emitted too, and WindowInSeconds is non-zero so
    // the TimeSpan literal is emitted rather than the null window.
    //
    // Required is on, so DeduplicationIdMissingFrame and DeduplicationProblemDetailsFrame's 400 for a missing key
    // are woven in too (they render F# since GH-6414).
    [DeduplicatedWithResponse(DeduplicationScope.Tenant | DeduplicationScope.User | DeduplicationScope.Endpoint,
        Required = true, WindowInSeconds = 60)]
    [WolverinePost("/fsharp/deduplicated")]
    public ThingCreated Deduplicated(CreateThing command)
    {
        return new ThingCreated(command.Name);
    }

    // The same endpoint with StoreBody off, so the trailing storeBody argument of
    // CompleteDeduplicatedRequest is emitted. The endpoint above covers the call without it.
    [DeduplicatedWithResponse(DeduplicationScope.Tenant | DeduplicationScope.User | DeduplicationScope.Endpoint,
        Required = false, WindowInSeconds = 60, StoreBody = false)]
    [WolverinePost("/fsharp/deduplicated-without-body")]
    public ThingCreated DeduplicatedWithoutBody(CreateThing command)
    {
        return new ThingCreated(command.Name);
    }

    // GH-6414. [Deduplicated] with no transaction for the claim to ride: the 400 for a missing key, the claim, the
    // 409 refusal with its outcome record, and the try/with that gives the claim back on a failure or an error status.
    // WindowInSeconds is non-zero so the TimeSpan literal is emitted.
    [Deduplicated(WindowInSeconds = 60)]
    [WolverinePost("/fsharp/once")]
    public ThingCreated Once(CreateThing command)
    {
        return new ThingCreated(command.Name);
    }

    // GH-6414. A replayed request answered with a bare 200 rather than a problem document
    [Deduplicated(DuplicateStatusCode = 200, Required = false)]
    [WolverinePost("/fsharp/once-quietly")]
    public ThingCreated OnceQuietly(CreateThing command)
    {
        return new ThingCreated(command.Name);
    }
}

/// <summary>
///     A minimal endpoint for exercising <c>MaybeEndWithResultFrame.GenerateFSharpCode</c>:
///     the codegen sample manually prepends a static auth-check call and wraps its IResult
///     return in <c>MaybeEndWithResultFrame</c>.
/// </summary>
public class AuthedEndpoints
{
    [WolverineGet("/fsharp/authed")]
    public string Get() => "authed";
}

/// <summary>
///     Static helper whose return value (<c>IResult</c>) is used by the codegen sample to
///     construct a <c>MaybeEndWithResultFrame</c> without registering <c>ResultContinuationPolicy</c>.
/// </summary>
public static class AuthHelpers
{
    public static IResult CheckAuth() => WolverineContinue.Result();
}

/// <summary>An enum bound from repeated query string values, case-insensitively.</summary>
public enum ThingColor
{
    Red,
    Green
}

/// <summary>
///     A [FromQuery] type with no constructor arguments, so its settable collection properties bind one by one
///     (property mode of <c>ParsedArrayQueryStringValue</c> and <c>ParsedCollectionQueryStringValue</c>).
/// </summary>
public class ThingQuery
{
    public string[] Tags { get; set; } = [];
    public int[] Ids { get; set; } = [];
    public List<int> Pages { get; set; } = [];
}

/// <summary>
///     Arrays and collections bound from repeated query string values (<c>?ids=1&amp;ids=2</c>): exercises
///     <c>ParsedArrayQueryStringValue</c> and <c>ParsedCollectionQueryStringValue</c> with string, parsed, enum and
///     single-value wrapper elements. Rendered with lenient query binding, where an unparseable value is skipped.
/// </summary>
public class QueryCollectionEndpoints
{
    [WolverineGet("/fsharp/query/tags")]
    public string Tags(string[] tags) => string.Join(",", tags);

    [WolverineGet("/fsharp/query/ids")]
    public string Ids(int[] ids) => string.Join(",", ids);

    [WolverineGet("/fsharp/query/colors")]
    public string Colors(ThingColor[] colors) => string.Join(",", colors);

    [WolverineGet("/fsharp/query/thing-ids")]
    public string ThingIds(ThingId[] thingIds) => string.Join(",", thingIds.Select(x => x.Value));

    [WolverineGet("/fsharp/query/labels")]
    public string Labels(Labeled<ThingColor>[] labels, Labeled<int> label)
        => $"{string.Join(",", labels.Select(x => x.Text))} {label.Text}";

    [WolverineGet("/fsharp/query/lists")]
    public string Lists(List<int> numbers, IReadOnlyList<string> names, IEnumerable<Guid> keys)
        => $"{numbers.Count} {names.Count} {keys.Count()}";

    [WolverineGet("/fsharp/query/bound")]
    public string Bound([FromQuery] ThingQuery query)
        => $"{query.Tags.Length} {query.Ids.Length} {query.Pages.Count}";
}

/// <summary>
///     The same bindings rendered with strict query binding (<c>RejectUnparseableQueryValues</c>, the 7.0 default),
///     where a present but unparseable value answers 400 with ProblemDetails. Two strict collections in one endpoint
///     nest one rejection guard inside the other.
/// </summary>
public class StrictQueryCollectionEndpoints
{
    [WolverineGet("/fsharp/strict/ids")]
    public string Ids(int[] ids) => string.Join(",", ids);

    [WolverineGet("/fsharp/strict/mixed")]
    public string Mixed(int[] ids, IReadOnlyList<Guid> keys, string[] tags)
        => $"{ids.Length} {keys.Count} {tags.Length}";
}

/// <summary>GH-6843: an [AsParameters] type mixing constructor and settable-property binding</summary>
public class StrictThingParameters
{
    public StrictThingParameters([FromQuery] int page, [FromHeader(Name = "x-region")] string? region)
    {
        Page = page;
        Region = region;
    }

    public int Page { get; }
    public string? Region { get; }

    [FromQuery] public int? Size { get; set; }
    [FromQuery] public ThingColor Color { get; set; }
    [FromHeader(Name = "x-count")] public int Count { get; set; }
    [FromQuery] public int[] Ids { get; set; } = [];
    [FromQuery] public List<Guid> Keys { get; set; } = [];
}

/// <summary>GH-6843: a [FromQuery] type bound through its settable properties</summary>
public class StrictThingQuery
{
    public int Page { get; set; }
    public ThingColor? Color { get; set; }
}

/// <summary>
///     GH-6843. Scalar query string, header and route values under strict binding (the 7.0 default): nullable, enum
///     and optional values, and the same as properties of [AsParameters] and [FromQuery] types
/// </summary>
public class StrictScalarEndpoints
{
    [WolverineGet("/fsharp/strict/scalars/{id}")]
    public string Scalars(Guid id, int page, int? size, ThingColor color, [FromHeader(Name = "x-count")] int count,
        [FromHeader(Name = "x-limit")] long? limit)
        => $"{id} {page} {size} {color} {count} {limit}";

    [WolverineGet("/fsharp/strict/optional/{number?}")]
    public string Optional(int? number) => number?.ToString() ?? "";

    [WolverineGet("/fsharp/strict/parameters")]
    public string Parameters([AsParameters] StrictThingParameters parameters) => parameters.Page.ToString();

    [WolverineGet("/fsharp/strict/query")]
    public string Query([FromQuery] StrictThingQuery query) => query.Page.ToString();
}

/// <summary>
///     GH-6320. Query string, header and form names that are not identifiers, and one holding a quote, a backtick
///     and a backslash, which F# string literals have to escape the way C# ones do.
/// </summary>
public class BindingNameEndpoints
{
    [WolverineGet("/fsharp/names/query")]
    public string Query([FromQuery(Name = "filter[name]")] string? name) => name ?? "";

    [WolverineGet("/fsharp/names/query-array")]
    public string QueryArray([FromQuery(Name = "filter[tags]")] string[] tags) => string.Join(",", tags);

    [WolverineGet("/fsharp/names/query-list")]
    public string QueryList([FromQuery(Name = "say \"hi`\\")] List<int> codes) => string.Join(",", codes);

    [WolverineGet("/fsharp/names/header")]
    public string Header([FromHeader(Name = "x-tick`d")] string? value) => value ?? "";

    [WolverinePost("/fsharp/names/form")]
    public string Form([FromForm(Name = "user[name]")] string? name) => name ?? "";

    // GH-6322: F# keywords, and two names that sanitise to the same identifier
    [WolverineGet("/fsharp/names/keyword")]
    public string Keyword([FromQuery(Name = "let")] string? value, [FromQuery(Name = "type")] int kind) =>
        $"{value}|{kind}";

    [WolverineGet("/fsharp/names/keyword-list")]
    public string KeywordList([FromQuery(Name = "match")] List<int> values) => string.Join(",", values);

    [WolverineGet("/fsharp/names/collide")]
    public string Collide([FromQuery(Name = "a[b]")] string? first, [FromQuery(Name = "a_b_")] string? second) =>
        $"{first}|{second}";
}

/// <summary>
///     GH-6323. A route pattern holding a backtick, which SourceWriter rewrites to a double quote, and a regex
///     constraint's backslash. TagHttpHandlerFrame embeds the pattern as the <c>http.route</c> tag.
/// </summary>
public class RoutePatternEndpoints
{
    [WolverineGet(@"/fsharp/tick`d/{id:regex(^\d+$)}")]
    public string Get(string id) => id;
}

// GH-6861: a single-value wrapper around a DateOnly
public readonly record struct ThingDay(DateOnly Value);

/// <summary>
///     GH-6861. DateOnly values read as yyyy-MM-dd only (WolverineHttpOptions.ParseDateOnlyAsIsoOnly): a required and
///     an optional route value, scalar, nullable and repeated query string values, a header, a form value, a wrapper,
///     and the members of a [FromQuery] type, which bind nested
/// </summary>
public class IsoDateOnlyEndpoints
{
    [WolverineGet("/fsharp/iso/{day}")]
    public string Route(DateOnly day) => day.ToString("O");

    [WolverineGet("/fsharp/iso/optional/{day?}")]
    public string Optional(DateOnly? day) => day?.ToString("O") ?? "";

    [WolverineGet("/fsharp/iso/query")]
    public string Query(DateOnly from, DateOnly? to, DateOnly[] holidays, List<DateOnly> closures, ThingDay pinned)
        => $"{from} {to} {holidays.Length} {closures.Count} {pinned.Value}";

    [WolverineGet("/fsharp/iso/header")]
    public string Header([FromHeader(Name = "x-day")] DateOnly day, [FromHeader(Name = "x-until")] DateOnly? until)
        => $"{day} {until}";

    [WolverinePost("/fsharp/iso/form")]
    public string Form([FromForm] DateOnly day) => day.ToString("O");

    [WolverineGet("/fsharp/iso/wrapper/{day}")]
    public string Wrapper(ThingDay day) => day.Value.ToString("O");

    [WolverineGet("/fsharp/iso/range")]
    public string Range([FromQuery] IsoDateRange range) => $"{range.From} {range.To}";
}

/// <summary>GH-6861. A [FromQuery] type whose DateOnly members bind nested</summary>
public class IsoDateRange
{
    public DateOnly From { get; set; }
    public DateOnly? To { get; set; }
}
