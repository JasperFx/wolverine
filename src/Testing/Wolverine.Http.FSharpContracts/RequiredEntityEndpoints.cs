using Wolverine.Persistence;
using Wolverine.Marten;

namespace Wolverine.Http.FSharpContracts;

// GH-6438: required [Entity] and [ReadAggregate] loads on Marten-backed endpoints. Their missing-resource guards are
// rendered as F# by HttpFSharpCodegenSample, from the same Marten host as the read-your-writes endpoints.

public static class RequiredEntityEndpoints
{
    // An empty 404 when the document is missing
    [WolverineGet("/fsharp/points-view/{id}")]
    public static PointsView Show([Entity] PointsView view) => view;

    // A 404 with a ProblemDetails body when the document is missing
    [WolverineGet("/fsharp/points-view/{id}/problem")]
    [ProblemDetailsIfMissing]
    public static PointsView ShowWithProblem([Entity] PointsView view) => view;

    // An empty 404 when the aggregate's stream is missing
    [WolverineGet("/fsharp/points-total/{id}")]
    public static PointsView Total([ReadAggregate] PointsView view) => view;
}
