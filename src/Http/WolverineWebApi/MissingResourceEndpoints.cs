using System.ComponentModel.DataAnnotations;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;
using WolverineWebApi.Marten;
using WolverineWebApi.Todos;

namespace WolverineWebApi;

// GH-6275: a ProblemDetails body with the 404 for a missing resource, on every declarative loading path

public record MissingWidget(int Id, string Name);

#region sample_problem_details_if_missing
// Every missing resource on these endpoints is a 404 with a ProblemDetails body
// rather than an empty 404
[ProblemDetailsIfMissing]
public static class ProblemDetailsIfMissingEndpoints
{
    // A null response body
    [WolverineGet("/missing/problem/widget/{id}")]
    public static MissingWidget? GetWidget(int id) => null;

    // A [Entity] load that finds nothing, with the default OnMissing.Simple404
    [WolverineGet("/missing/problem/todo/{id}")]
    public static Todo2 GetTodo([Entity] Todo2 todo) => todo;

    // A Marten aggregate that does not exist
    [WolverineGet("/missing/problem/order/{id}")]
    public static Order GetOrder(Guid id, [ReadAggregate] Order order) => order;

    // One endpoint opting back out to the empty 404
    [NotFoundIfMissing]
    [WolverineGet("/missing/problem/empty/{id}")]
    public static MissingWidget? GetEmpty(int id) => null;
}
#endregion

public static class ProblemDetailsIfMissingRequiredEndpoint
{
    public static MissingWidget? Load(int id) => null;

    #region sample_problem_details_if_missing_on_a_required_parameter
    [ProblemDetailsIfMissing]
    [WolverineGet("/missing/problem/required/{id}")]
    public static string Get([Required] MissingWidget widget) => widget.Name;
    #endregion
}

public static class ProblemDetailsIfMissingStringEndpoint
{
    [ProblemDetailsIfMissing]
    [WolverineGet("/missing/problem/text")]
    public static string? Get() => null;
}

public static class ProblemDetailsIfMissingStillEmptyEndpoints
{
    // No attribute and the application default: still an empty 404
    [WolverineGet("/missing/empty/widget/{id}")]
    public static MissingWidget? GetWidget(int id) => null;

    // [NoContentIfMissing] beats the problem body for a null response body on a GET
    [ProblemDetailsIfMissing]
    [NoContentIfMissing]
    [WolverineGet("/missing/problem/no-content")]
    public static MissingWidget? GetNoContent() => null;

    // An explicit OnMissing on the load keeps its own answer
    [ProblemDetailsIfMissing]
    [WolverineGet("/missing/problem/todo-400/{id}")]
    public static Todo2 GetTodo([Entity(OnMissing = OnMissing.ProblemDetailsWith400)] Todo2 todo) => todo;
}
