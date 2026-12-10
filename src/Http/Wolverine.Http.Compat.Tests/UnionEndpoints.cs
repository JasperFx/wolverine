#if NET11_0_OR_GREATER
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;

namespace Wolverine.Http.Compat.Tests;

// GH-6266: union types as the response of an endpoint

#region sample_union_response_cases
// 200, as nothing says otherwise
public record Shipped(string OrderId);

[ProducesResponseType(404)]
public record OrderMissing(string Message);

[ProducesResponseType(409)]
public record AlreadyShipped(string OrderId);

public union ShipOutcome(Shipped, OrderMissing, AlreadyShipped);
#endregion

/// <summary>Every case is an IResult</summary>
public union LookupOutcome(Ok<CompatDto>, NotFound);

/// <summary>An IHttpAware case beside a ProblemDetails</summary>
public union CreateOutcome(CreationResponse<CompatDto>, ProblemDetails);

/// <summary>No case says anything about HTTP, so this is written as JSON like any other resource</summary>
public union PlainOutcome(CompatDto, Shipped);

[ProducesResponseType(400)]
public record Refusal(string Reason);

[ProducesResponseType(409)]
public record HeldRefusal(string Reason, string HeldBy) : Refusal(Reason);

/// <summary>One case type derives from another, so the order the cases are tested in matters</summary>
public union ClaimOutcome(Shipped, Refusal, HeldRefusal);

/// <summary>An int case is the status code of an empty response, and a string case is text</summary>
public union RemoveOutcome(int, string, OrderMissing);

/// <summary>A union that is itself an IResult writes itself, as any other IResult does</summary>
public union SelfWritingOutcome(Ok<CompatDto>, NotFound) : IResult
{
    public Task ExecuteAsync(HttpContext httpContext) => ((IResult)Value!).ExecuteAsync(httpContext);
}

// Never returned from an endpoint: each is refused when it is read, the first only while Swashbuckle or NSwag is registered (GH-6406)
public union TwoCasesWithOneStatusCode(Shipped, CompatDto, OrderMissing);
public union NestedOutcome(ShipOutcome, OrderMissing);

// Not public, so it is not discovered as an endpoint: the chain is built by hand to see it refused
internal static class DeduplicatedUnionEndpoint
{
    [DeduplicatedWithResponse]
    [WolverinePost("/union/deduplicated")]
    public static ShipOutcome Post() => new Shipped("abc");
}

public record ShipOrder(string OrderId, string Kind);

[WolverineHandler]
public static class ShipOrderHandler
{
    public static ShipOutcome Handle(ShipOrder command) => UnionEndpoints.Decide(command.OrderId, command.Kind);
}

public static class UnionEndpoints
{
    public static ShipOutcome Decide(string orderId, string kind) => kind switch
    {
        "shipped" => new Shipped(orderId),
        "missing" => new OrderMissing($"No order {orderId}"),
        "conflict" => new AlreadyShipped(orderId),
        _ => default
    };

    [WolverineGet("/union/ship/{kind}")]
    public static ShipOutcome Ship(string kind) => Decide("abc", kind);

    [WolverineGet("/union/ship-async/{kind}")]
    public static async Task<ShipOutcome> ShipAsync(string kind)
    {
        await Task.Yield();
        return Decide("abc", kind);
    }

    #region sample_union_response_endpoint
    [WolverineGet("/union/ship-invoke/{kind}")]
    public static Task<ShipOutcome> ShipByInvoke(string kind, IMessageBus bus)
        => bus.InvokeAsync<ShipOutcome>(new ShipOrder("abc", kind));
    #endregion

    [WolverineGet("/union/lookup/{found}")]
    public static LookupOutcome Lookup(bool found)
        => found ? TypedResults.Ok(new CompatDto("found")) : TypedResults.NotFound();

    #region sample_union_response_with_http_aware_cases
    // public union CreateOutcome(CreationResponse<CompatDto>, ProblemDetails);

    [WolverinePost("/union/create/{ok}")]
    public static CreateOutcome Create(bool ok)
        => ok
            ? new CreationResponse<CompatDto>("/union/things/1", new CompatDto("made"))
            : new ProblemDetails { Status = 422, Title = "Not today" };
    #endregion

    [WolverineGet("/union/claim/{kind}")]
    public static ClaimOutcome Claim(string kind) => kind switch
    {
        "held" => new HeldRefusal("Somebody else has it", "Lando"),
        "refused" => new Refusal("Not ready"),
        _ => new Shipped("abc")
    };

    [WolverineDelete("/union/remove/{kind}")]
    public static RemoveOutcome Remove(string kind) => kind switch
    {
        "gone" => 204,
        "text" => "removed",
        _ => new OrderMissing("No such order")
    };

    [WolverineGet("/union/self-writing/{found}")]
    public static SelfWritingOutcome SelfWriting(bool found)
        => found ? TypedResults.Ok(new CompatDto("found")) : TypedResults.NotFound();

    [WolverineGet("/union/plain/{first}")]
    public static PlainOutcome Plain(bool first) => first ? new CompatDto("plain") : new Shipped("abc");
}
#endif
