using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Actors;
using Wolverine.Persistence;
using Wolverine.Runtime;

namespace Wolverine.Http.Runtime;

/// <summary>
///     GH-6284. The generated status endpoint of a saga or actor that implements
///     <see cref="IOperationStatus{TResult}" />. Wolverine maps it for every endpoint that returns
///     <see cref="AcceptedOperation{TOperation}" />; it is not called directly.
/// </summary>
public static class OperationStatusEndpoint<TOperation, TResult> where TOperation : IOperationStatus<TResult>
{
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError, "application/problem+json")]
    public static ProblemDetails Validate(TOperation operation) => OperationStatusResponses.ProblemFor(operation);

    public static OperationStatusResponse<TResult> Get([Entity(OperationStatusLink.IdParameter)] TOperation operation,
        HttpContext context) => OperationStatusResponses.ResponseFor(operation, context, (operation as Saga)?.CompletedAt);
}

/// <summary>
///     GH-6284. The generated status endpoint of an actor that does not implement
///     <see cref="IOperationStatus{TResult}" />: its status comes from the progress of its long-running step, asked of
///     the node that owns the actor's slot. Not called directly.
/// </summary>
public static class ActorOperationStatusEndpoint<TActor> where TActor : Saga
{
    public static async Task<ActorOperationStatus> LoadAsync(TActor actor, IWolverineRuntime runtime,
        IMessageContext context, CancellationToken cancellation)
    {
        var actors = (runtime as WolverineRuntime)?.Actors ?? throw new InvalidOperationException(
            $"{typeof(TActor).Name} is an actor, but actors are not turned on in this application");

        var progress = await actors.ProgressOfAsync(actor, context.TenantId, cancellation).ConfigureAwait(false);
        return new ActorOperationStatus(progress);
    }

    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status500InternalServerError, "application/problem+json")]
    public static ProblemDetails Validate(ActorOperationStatus status) => OperationStatusResponses.ProblemFor(status);

    public static OperationStatusResponse<ActorProgress> Get([Entity(OperationStatusLink.IdParameter)] TActor actor,
        ActorOperationStatus status, HttpContext context) => OperationStatusResponses.ResponseFor(status, context, actor.CompletedAt);
}

internal static class OperationStatusResponses
{
    public static ProblemDetails ProblemFor<TResult>(IOperationStatus<TResult> operation)
    {
        if (operation.Status != OperationState.Failed) return WolverineContinue.NoProblems;

        var problem = operation.Problem ?? new ProblemDetails { Title = "The operation failed" };
        problem.Status ??= StatusCodes.Status500InternalServerError;
        return problem;
    }

    /// <param name="completedAt">
    ///     GH-6483. <see cref="Saga.CompletedAt" /> of a retained saga. A saga that has completed is never reported as
    ///     still running, even if its own status was not moved on when it called <c>MarkCompleted()</c>, so a client
    ///     does not poll it until the retention period ends
    /// </param>
    public static OperationStatusResponse<TResult> ResponseFor<TResult>(IOperationStatus<TResult> operation,
        HttpContext context, DateTimeOffset? completedAt = null)
    {
        var status = operation.Status;
        if (status == OperationState.Running && completedAt.HasValue)
        {
            status = OperationState.Completed;
        }

        if (status == OperationState.Running)
        {
            var settings = context.GetEndpoint()?.Metadata.GetMetadata<OperationStatusSettings>();
            context.Response.Headers.RetryAfter = settings?.RetryAfter ??
                                                  OperationStatusSettings.DefaultRetryAfterSeconds.ToString();
        }

        return new OperationStatusResponse<TResult>(status, operation.Result);
    }
}
