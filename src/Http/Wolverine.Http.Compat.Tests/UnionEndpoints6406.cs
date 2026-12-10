#if NET11_0_OR_GREATER
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http.Compat.Tests;

// GH-6406: several union cases on one status code

#region sample_union_response_cases_sharing_a_status_code
public record SeatTaken(string SeatId);

// Two bodies for the 409, each written as it is
[ProducesResponseType(409)]
public record SeatHeld(string HeldBy, DateTimeOffset HeldUntil);

[ProducesResponseType(409)]
public record SeatInvalid(string[] Errors);

public union SeatOutcome(SeatTaken, SeatHeld, SeatInvalid);
#endregion

// Never returned from an endpoint: a JSON case and a text case cannot share a status code
public union MixedContentOn200(CompatDto, string, OrderMissing);

public static class UnionEndpoints6406
{
    [WolverinePost("/union/seat/{kind}")]
    public static SeatOutcome TakeSeat(string kind) => kind switch
    {
        "held" => new SeatHeld("Lando", new DateTimeOffset(2026, 12, 10, 12, 0, 0, TimeSpan.Zero)),
        "invalid" => new SeatInvalid(["No such seat"]),
        _ => new SeatTaken("12A")
    };
}
#endif
