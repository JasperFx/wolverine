namespace WolverineBehaviouralFSharpHttpApp

open System
open System.Collections.Concurrent
open System.Collections.Generic
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Mvc
open Wolverine
open Wolverine.Http

/// What ran, so the behavioural test can assert that a stopped request never reached its endpoint
module HttpSink =
    let calls = ConcurrentQueue<string>()
    let record (call: string) = calls.Enqueue call
    let reset () = calls.Clear()
    let all () = calls.ToArray()

type GateRequest = { Open: bool }

// begin-snippet: sample_fsharp_before_returning_iresult
type GateEndpoint =
    // Anything but WolverineContinue.Result() stops the request
    static member Before(request: GateRequest) : IResult =
        if request.Open then WolverineContinue.Result() else Results.Unauthorized()

    [<WolverinePost("/fsharp/gate")>]
    static member Post(request: GateRequest) =
        HttpSink.record "gate"
        "passed"
// end-snippet

type NumberRequest = { Number: int }

// begin-snippet: sample_fsharp_validate_returning_problem_details
type ProblemDetailsEndpoint =
    static member Validate(request: NumberRequest) : ProblemDetails =
        if request.Number > 5 then
            ProblemDetails(Status = 400, Detail = "Number is bigger than 5")
        else
            WolverineContinue.NoProblems

    [<WolverinePost("/fsharp/problems")>]
    static member Post(request: NumberRequest) =
        HttpSink.record "problems"
        "accepted"
// end-snippet

type NamedRequest = { Name: string }

type SimpleValidationEndpoint =
    static member Validate(request: NamedRequest) : IEnumerable<string> =
        seq { if String.IsNullOrEmpty request.Name then yield "Name is required" }

    [<WolverinePost("/fsharp/named")>]
    static member Post(request: NamedRequest) =
        HttpSink.record "named"
        request.Name

type CreateWidget = { Name: string }
type WidgetCreated = { Name: string }

type WidgetEndpoint =
    // A struct tuple: Wolverine reads System.ValueTuple returns as several values, not F#'s default System.Tuple
    [<WolverinePost("/fsharp/widgets")>]
    static member Post(command: CreateWidget) : struct (CreationResponse * WidgetCreated) =
        HttpSink.record "widget"
        struct (CreationResponse("/fsharp/widgets/" + command.Name), { WidgetCreated.Name = command.Name })

type StatusEndpoint =
    [<WolverinePost("/fsharp/status")>]
    static member Post(request: NumberRequest) : int = if request.Number > 0 then 202 else 400
