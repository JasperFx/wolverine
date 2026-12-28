using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Actors;
using Wolverine.Attributes;

namespace Wolverine.Http.Runtime;

/// <summary>
///     GH-7047. The endpoint <see cref="WolverineHttpOptions.AskActor{TMessage,TAnswer}(HttpMethod,string,TimeSpan?,Action{HttpChain}?)" />
///     generates: the request body is the message, asked of its actor through the actor's mailbox, and the answer is
///     the response body. <see cref="ActorAskProblems" /> answers a refused, timed-out or failed ask
/// </summary>
public static class ActorAskEndpoint<TMessage, TAnswer> where TMessage : notnull
{
    [Middleware(typeof(ActorAskProblems))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicMethods, typeof(ActorAskProblems))]
    public static Task<TAnswer> AskAsync(TMessage message, IMessageBus bus, HttpContext context)
    {
        // The timeout is the endpoint's, carried on its metadata
        var timeout = context.GetEndpoint()?.Metadata.GetMetadata<AskActorAttribute>()?.Timeout;
        return ActorAsks.AskAsync<TAnswer>(bus, message, timeout, context.RequestAborted);
    }
}

/// <summary>
///     GH-7047. The fixed answers of an ask endpoint: 409 for a refused ask, 504 for one that timed out and 500 for one
///     whose handler failed, each as ProblemDetails naming the actor
/// </summary>
public static class ActorAskProblems
{
    public const int RefusedStatusCode = StatusCodes.Status409Conflict;
    public const int TimedOutStatusCode = StatusCodes.Status504GatewayTimeout;
    public const int FailedStatusCode = StatusCodes.Status500InternalServerError;

    public static ProblemDetails OnException(ActorAskRefusedException ex)
    {
        var problem = problemFor(ex, RefusedStatusCode, "The actor refused the ask", ex.Actor);
        problem.Extensions["reason"] = ex.Reason.ToString();
        return problem;
    }

    public static ProblemDetails OnException(ActorAskTimeoutException ex)
    {
        var problem = problemFor(ex, TimedOutStatusCode, "The actor did not answer in time", ex.Actor);
        problem.Extensions["timeoutMilliseconds"] = (int)ex.Timeout.TotalMilliseconds;
        return problem;
    }

    public static ProblemDetails OnException(ActorAskFailedException ex) =>
        problemFor(ex, FailedStatusCode, "The actor's handler failed the ask", ex.Actor);

    private static ProblemDetails problemFor(Exception ex, int status, string title, string? actor)
    {
        var problem = new ProblemDetails
        {
            Status = status,
            Title = title,
            // GH-6202: the message without the error reference line its exception ends with
            Detail = WolverineErrorReference.MessageForClients(ex)
        };

        if (actor != null) problem.Extensions["actor"] = actor;
        return problem;
    }
}
