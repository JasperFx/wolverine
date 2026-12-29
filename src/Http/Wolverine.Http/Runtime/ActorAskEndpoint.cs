using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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
///     whose handler failed, each as ProblemDetails naming the actor. The 500 does not carry the handler's failure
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

    /// <summary>
    ///     The handler's failure is not the client's to read, so the <c>detail</c> is
    ///     <see cref="ActorAskFailedException.DetailForClients" />, the answer carries the <c>traceId</c>, and the failure
    ///     is logged here at Error with the actor, the message type and that same trace id. The handler's own exception is
    ///     logged where it ran, by the node that owns the actor
    /// </summary>
    public static ProblemDetails OnException(ActorAskFailedException ex, HttpContext context)
    {
        var traceId = Activity.Current?.Id ?? context.TraceIdentifier;
        var messageType = context.GetEndpoint()?.Metadata.GetMetadata<IAcceptsMetadata>()?.RequestType;

        var logger = context.RequestServices.GetService<ILoggerFactory>()?.CreateLogger(typeof(ActorAskProblems));
        logger?.LogError(ex,
            "The ask of {MessageType} to actor {Actor} from {Method} {Path} failed in the actor's handler; answered {StatusCode} with traceId {TraceId}",
            messageType?.FullNameInCode() ?? "(unknown)", ex.Actor ?? "(unknown)", context.Request.Method,
            context.Request.Path.Value, FailedStatusCode, traceId);

        var problem = new ProblemDetails
        {
            Status = FailedStatusCode,
            Title = "The actor's handler failed the ask",
            Detail = ActorAskFailedException.DetailForClients
        };

        if (ex.Actor != null) problem.Extensions["actor"] = ex.Actor;
        problem.Extensions["traceId"] = traceId;
        return problem;
    }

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
