using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http.FSharpContracts;

// GH-6753: the middleware conventions the docs show most, rendered as F#. Each stops the request from a method
// that runs before the endpoint, which in F# has to be an if/else: a `return ()` inside task { } does not leave it.

public record CheckedNumber(int Number);

public record NamedThing(string Name);

public record GatedThing(bool Open);

// A Validate method returning ProblemDetails
public static class ProblemDetailsEndpoints
{
    public static ProblemDetails Validate(CheckedNumber command) => command.Number > 5
        ? new ProblemDetails { Status = 400, Detail = "Number is bigger than 5" }
        : WolverineContinue.NoProblems;

    [WolverinePost("/fsharp/problems")]
    public static string Post(CheckedNumber command) => "ok";
}

// A Validate method returning IEnumerable<string>
public static class SimpleValidationEndpoints
{
    public static IEnumerable<string> Validate(NamedThing thing)
    {
        if (string.IsNullOrEmpty(thing.Name)) yield return "Name is required";
    }

    [WolverinePost("/fsharp/simple-validation")]
    public static string Post(NamedThing thing) => thing.Name;
}

// A Validate method returning RequirementResult
public static class RequirementResultEndpoints
{
    public static RequirementResult Validate(NamedThing thing) => string.IsNullOrEmpty(thing.Name)
        ? new RequirementResult(HandlerContinuation.Stop, ["Name is required"])
        : RequirementResult.AllGood();

    [WolverinePut("/fsharp/requirement")]
    public static string Put(NamedThing thing) => thing.Name;
}

// A Before method returning IResult
public static class IResultMiddlewareEndpoints
{
    public static IResult Before(GatedThing thing) => thing.Open ? WolverineContinue.Result() : Results.Unauthorized();

    [WolverinePost("/fsharp/gated")]
    public static string Post(GatedThing thing) => "passed";
}

// An int return is the status code
public static class StatusCodeEndpoints
{
    [WolverinePost("/fsharp/status")]
    public static int Post(CheckedNumber command) => command.Number > 0 ? 201 : 400;
}

// GH-6753: [ResponseCache] writes the cache-control and vary headers
public static class ResponseCacheEndpoints
{
    [WolverineGet("/fsharp/cache/one"), ResponseCache(Duration = 3, VaryByHeader = "accept-encoding", NoStore = false)]
    public static string GetOne() => "one";

    [WolverineGet("/fsharp/cache/two"), ResponseCache(Duration = 10, NoStore = true)]
    public static string GetTwo() => "two";
}

// A message handler whose Validate returns ProblemDetails, in an application that uses Wolverine.Http
public record CheckedMessage(int Number);

public static class CheckedMessageHandler
{
    public static ProblemDetails Validate(CheckedMessage message) => message.Number > 5
        ? new ProblemDetails { Status = 400, Detail = "Number is bigger than 5" }
        : WolverineContinue.NoProblems;

    public static void Handle(CheckedMessage message)
    {
    }
}
