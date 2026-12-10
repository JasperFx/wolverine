#if NET11_0_OR_GREATER
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http.Compat.Tests;

// GH-6402: feedback on union responses from the first application to use them

/// <summary>No case declares 404, yet default(TUnion) is answered with one</summary>
public union ReviewOutcome(Shipped, Refusal);

#region sample_union_response_several_bodies_for_one_status
// One case for the 409, written as whichever shape it holds, with a "$type" naming the shape
[ProducesResponseType(409)]
[JsonDerivedType(typeof(ClaimHeld), "held")]
[JsonDerivedType(typeof(ClaimInvalid), "invalid")]
public abstract record ClaimConflict;

public record ClaimHeld(string HeldBy, DateTimeOffset HeldUntil) : ClaimConflict;

public record ClaimInvalid(string[] Errors) : ClaimConflict;

public record ClaimGranted(string ClaimId);

public union ClaimAttemptOutcome(ClaimGranted, ClaimConflict);
#endregion

public static class UnionEndpoints6402
{
    [WolverineGet("/union/review/{kind}")]
    public static ReviewOutcome Review(string kind) => kind switch
    {
        "shipped" => new Shipped("abc"),
        "refused" => new Refusal("Not ready"),
        _ => default
    };

    [NoContentIfMissing]
    [WolverineGet("/union/review-or-nothing/{kind}")]
    public static ReviewOutcome ReviewOrNothing(string kind) => Review(kind);

    [WolverinePost("/union/attempt-claim/{kind}")]
    public static ClaimAttemptOutcome AttemptClaim(string kind) => kind switch
    {
        "held" => new ClaimHeld("Lando", new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)),
        "invalid" => new ClaimInvalid(["No such slot"]),
        _ => new ClaimGranted("claim-1")
    };
}
#endif
