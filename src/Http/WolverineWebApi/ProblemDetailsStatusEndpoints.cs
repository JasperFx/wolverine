using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;

namespace WolverineWebApi;

// GH-6292: the status a ProblemDetails continuation answers, as OpenAPI describes it

public record ReserveSeat(int Number);

#region sample_declaring_the_status_of_a_problem_details_continuation
public static class ReserveSeatEndpoint
{
    // Without the attribute, a ProblemDetails from a Validate or Before method is
    // described as a 400. The attribute says which status this one really answers
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status409Conflict, "application/problem+json")]
    public static ProblemDetails Validate(ReserveSeat command)
    {
        if (command.Number > 100)
        {
            return new ProblemDetails
            {
                Status = StatusCodes.Status409Conflict,
                Detail = "That seat is already taken"
            };
        }

        return WolverineContinue.NoProblems;
    }

    [WolverinePost("/problems/declared-status")]
    public static string Post(ReserveSeat command) => "Reserved";
}
#endregion

public static class BeforeWithDeclaredStatusEndpoint
{
    // Response metadata on any middleware method is part of the endpoint's description
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    public static IResult Before(ReserveSeat command)
        => command.Number < 0 ? Results.StatusCode(StatusCodes.Status403Forbidden) : WolverineContinue.Result();

    [WolverinePost("/problems/declared-status/before")]
    public static string Post(ReserveSeat command) => "Reserved";
}
