using System.ComponentModel;
using JasperFx.Core.Reflection;
using Wolverine.Runtime;
using Wolverine.Runtime.RemoteInvocation;

namespace Wolverine.Actors;

// GH-7047. The ask's outcomes, moved to core from WolverineFx.Actors (type-forwarded there, so nothing that compiled
// against the package breaks), so that Wolverine.Http and Wolverine.Grpc can answer them with a status code without
// referencing the actor package. The ask itself stays in the package, reached through IActorsRuntime.AskAsync

/// <summary>
///     GH-6939. Why an ask through an actor's mailbox was refused without being run
/// </summary>
public enum ActorAskRefusal
{
    /// <summary>The actor asked is already waiting on this chain of asks (A asks B asks A, or A asks A)</summary>
    Cycle,

    /// <summary>The chain of actors waiting on one another would be longer than <c>ActorOptions.MaxAskChainLength</c></summary>
    ChainTooLong,

    /// <summary>The actor asked is paused. The ask is not kept, so it does not run after the actor is resumed</summary>
    Paused,

    /// <summary>The actor asked is parked by its failure budget (GH-6943). The ask is not kept</summary>
    Parked,

    /// <summary>The message is not handled by any actor type of this application</summary>
    UnknownActorType
}

/// <summary>
///     GH-6939. No answer came within the ask's timeout. The message may still have been handled, or be handled later
///     unless it expired first
/// </summary>
public class ActorAskTimeoutException : TimeoutException
{
    public ActorAskTimeoutException(string? actor, TimeSpan timeout, string messageType)
        : base($"No answer from actor {actor ?? "(unknown)"} to {messageType} within {timeout.TotalMilliseconds} ms")
    {
        Actor = actor;
        Timeout = timeout;
    }

    /// <summary>The identity of the actor that was asked</summary>
    public string? Actor { get; }

    public TimeSpan Timeout { get; }
}

/// <summary>
///     GH-6939. The ask was refused without being run: by the caller before anything was sent (a cycle, a chain that is
///     too long, a message no actor handles), or at once by the node that owns the actor (paused, parked)
/// </summary>
public class ActorAskRefusedException : WolverineRequestReplyException
{
    public ActorAskRefusedException(string? actor, ActorAskRefusal reason, string message)
        : base($"The ask to actor {actor ?? "(unknown)"} was refused ({reason}): {message}")
    {
        Actor = actor;
        Reason = reason;
    }

    /// <summary>The identity of the actor that was asked</summary>
    public string? Actor { get; }

    public ActorAskRefusal Reason { get; }
}

/// <summary>
///     GH-6939. The actor's handler failed the ask. Nothing it did was saved, and the ask is neither retried (beyond the
///     one retry after a stale copy of the actor) nor dead-lettered: the failure is the caller's to handle
/// </summary>
public class ActorAskFailedException : WolverineRequestReplyException
{
    /// <summary>
    ///     GH-7047. What the generated HTTP endpoints and gRPC methods tell a client whose ask failed: a ProblemDetails
    ///     <c>detail</c> or a gRPC status detail. The handler's failure stays on the server, in its log, as Wolverine.HTTP
    ///     keeps an unhandled exception's message from its clients
    /// </summary>
    public const string DetailForClients = "The actor's handler failed the ask. The failure is logged on the server.";

    public ActorAskFailedException(string? actor, string failure)
        : base($"The ask to actor {actor ?? "(unknown)"} failed: {failure}")
    {
        Actor = actor;
    }

    /// <summary>The identity of the actor that was asked</summary>
    public string? Actor { get; }
}

/// <summary>
///     GH-7047. Declares that a code-first gRPC method asks the actor its request names, through the actor's mailbox
///     (<c>AskActorAsync()</c> from WolverineFx.Actors), instead of invoking the request's handler inline. The method's
///     response type is the answer. A refused ask answers <c>FAILED_PRECONDITION</c>, a timed-out one
///     <c>DEADLINE_EXCEEDED</c> and a failed one <c>INTERNAL</c>. Wolverine.Http's <c>AskActor&lt;TMessage, TAnswer&gt;()</c>
///     endpoints carry it as endpoint metadata
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class AskActorAttribute : Attribute
{
    /// <summary>
    ///     How long to wait for the actor's answer, in milliseconds. Zero, the default, waits
    ///     <c>ActorOptions.DefaultAskTimeout</c>
    /// </summary>
    public int TimeoutMilliseconds { get; set; }

    /// <summary>The ask's own timeout, or null for <c>ActorOptions.DefaultAskTimeout</c></summary>
    public TimeSpan? Timeout => TimeoutMilliseconds > 0 ? TimeSpan.FromMilliseconds(TimeoutMilliseconds) : null;
}

/// <summary>
///     GH-7047. The entry point of the HTTP endpoints and gRPC methods Wolverine generates for an ask. Application code
///     asks with <c>AskActorAsync&lt;T&gt;()</c> from WolverineFx.Actors
/// </summary>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class ActorAsks
{
    /// <summary>
    ///     Ask the actor <paramref name="message" /> names through its mailbox, as <c>AskActorAsync&lt;T&gt;()</c> does
    /// </summary>
    /// <exception cref="ActorAskTimeoutException">No answer in time</exception>
    /// <exception cref="ActorAskRefusedException">Refused without being run</exception>
    /// <exception cref="ActorAskFailedException">The actor's handler failed</exception>
    public static Task<T> AskAsync<T>(IMessageBus bus, object message, TimeSpan? timeout,
        CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(bus);

        var runtime = (bus as MessageBus)?.Runtime as WolverineRuntime ?? throw new ArgumentOutOfRangeException(
            nameof(bus), $"{bus.GetType().FullNameInCode()} cannot ask an actor; use the IMessageBus Wolverine provides");

        var actors = runtime.Actors ?? throw new InvalidOperationException(
            "Asking an actor needs actors turned on with opts.UseActors() from WolverineFx.Actors");

        return actors.AskAsync<T>(bus, message, timeout, cancellation);
    }
}
