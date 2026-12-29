using Grpc.Core;
using JasperFx;
using JasperFx.Events;
using Wolverine.Actors;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Grpc;

/// <summary>
///     Maps common .NET exceptions to gRPC <see cref="StatusCode"/> values following
///     <see href="https://google.aip.dev/193">Google AIP-193</see> — the cross-language standard
///     for gRPC error semantics. Applied by <see cref="WolverineGrpcExceptionInterceptor"/>
///     at the gRPC adapter boundary so Wolverine handlers can throw ordinary .NET exceptions
///     and clients see idiomatic gRPC status codes without boilerplate.
/// </summary>
/// <remarks>
///     This is intentionally a small, opinionated default table. A user-configurable policy
///     and opt-in <c>google.rpc.Status</c> rich error details are planned as a later enhancement
///     — until then, unknown exceptions map to <see cref="StatusCode.Internal"/>.
/// </remarks>
public static class WolverineGrpcExceptionMapper
{
    /// <summary>
    ///     Map a .NET exception to its canonical gRPC <see cref="StatusCode"/>.
    /// </summary>
    /// <param name="exception">The exception thrown by a Wolverine handler or the gRPC adapter itself.</param>
    /// <returns>
    ///     The mapped status code, or <see cref="StatusCode.Internal"/> for unmapped exception types.
    ///     An <see cref="RpcException"/> is returned as-is (its original status code preserved).
    /// </returns>
    public static StatusCode Map(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        return exception switch
        {
            RpcException rpc => rpc.StatusCode,

            // GH-7047. An actor ask: refused without being run (the actor is paused or parked, or the chain of asks
            // would close a cycle) is the actor's state, not a fault, and retrying is no use until that changes. A
            // failed one is the actor's handler throwing. A timed-out one is a TimeoutException, DEADLINE_EXCEEDED below
            ActorAskRefusedException => StatusCode.FailedPrecondition,
            ActorAskFailedException => StatusCode.Internal,

            OperationCanceledException => StatusCode.Cancelled,
            TimeoutException => StatusCode.DeadlineExceeded,

            // GH-3385. The request reached a saga handler that identifies its saga from the envelope
            // (a `saga-id` header or [SagaIdentity] on a header), and no saga id could be resolved.
            // Over a gRPC hop that is not a transient server fault — it is a contract problem that
            // the caller cannot fix by retrying, because the header never crosses the hop at all.
            // InvalidArgument per AIP-193, with a detail that says what to do about it.
            IndeterminateSagaStateIdException => StatusCode.InvalidArgument,

            // GH-5983. A failed optimistic concurrency check, such as an expected stream version the stream is not at
            // (or a stream that does not exist yet), is a conflict the caller can resolve by re-reading and retrying:
            // Aborted per AIP-193. StreamLockedException derives from ConcurrencyException and is the same conflict.
            ConcurrencyException => StatusCode.Aborted,
            ExistingStreamIdCollisionException => StatusCode.AlreadyExists,

            // A required entity or aggregate the handler loads was missing and its OnMissing asks for an exception
            RequiredDataMissingException => StatusCode.NotFound,

            // GH-6760. A message for a saga (or an actor, which is a saga) that does not exist in storage. The caller
            // named something that is not there, the same answer as a missing aggregate above, not a server fault
            UnknownSagaException => StatusCode.NotFound,

            ArgumentException => StatusCode.InvalidArgument,
            KeyNotFoundException => StatusCode.NotFound,
            FileNotFoundException => StatusCode.NotFound,
            DirectoryNotFoundException => StatusCode.NotFound,
            UnauthorizedAccessException => StatusCode.PermissionDenied,
            InvalidOperationException => StatusCode.FailedPrecondition,
            NotImplementedException => StatusCode.Unimplemented,
            NotSupportedException => StatusCode.Unimplemented,
            _ => StatusCode.Internal
        };
    }

    /// <summary>
    ///     Convert an arbitrary exception into an <see cref="RpcException"/> with a mapped status code.
    ///     If <paramref name="exception"/> is already an <see cref="RpcException"/>, returns it unchanged.
    /// </summary>
    /// <param name="exception">The exception to convert.</param>
    public static RpcException ToRpcException(Exception exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        if (exception is RpcException existing)
        {
            return existing;
        }

        var status = new Status(Map(exception), detailFor(exception));
        return new RpcException(status);
    }

    // GH-3385: the core exception's message ("Could not determine a valid saga state id for
    // Envelope ...") is true but useless to someone calling a gRPC service — it names no cause and
    // no remedy, and the remedy is not obvious, because the reason the id is missing is that the
    // saga-id header does not cross a gRPC hop at all. Say that, and say what to do instead.
    private static string detailFor(Exception exception)
    {
        if (exception is IndeterminateSagaStateIdException)
        {
            return
                "Could not determine a saga id for this request. A saga started or continued over a gRPC hop must carry its identity ON THE MESSAGE BODY: the 'saga-id' envelope header is not propagated across a gRPC call, so a header-identified saga cannot work over gRPC. Put the saga identity on the request message itself (a property Wolverine can match to the saga id, or one marked with [SagaIdentity]). See https://wolverinefx.net/guide/grpc/sagas.html";
        }

        return DetailForClients(exception);
    }

    /// <summary>
    ///     The status detail a client gets for <paramref name="exception" />: its message without the error reference line
    ///     (GH-6202), except for a failed actor ask, whose handler's failure stays on the server (GH-7047)
    /// </summary>
    internal static string DetailForClients(Exception exception)
    {
        if (exception is ActorAskFailedException) return ActorAskFailedException.DetailForClients;

        // GH-6202: without the error reference line the exception's own message ends with
        return WolverineErrorReference.MessageForClients(exception);
    }

    /// <summary>
    ///     The inverse of <see cref="Map"/> — maps an incoming <see cref="RpcException"/>
    ///     back to an idiomatic .NET exception type for client-side consumers. Applied by the
    ///     client-side <c>WolverineGrpcClientExceptionInterceptor</c> so Wolverine callers
    ///     can <c>catch (KeyNotFoundException)</c> instead of branching on
    ///     <see cref="RpcException.StatusCode"/> — symmetric to how the server side maps
    ///     ordinary .NET exceptions to status codes.
    /// </summary>
    /// <param name="exception">The gRPC exception raised by the client runtime.</param>
    /// <returns>
    ///     A typed .NET exception corresponding to <see cref="RpcException.StatusCode"/>, or the
    ///     original <see cref="RpcException"/> when no canonical .NET type exists for the code.
    ///     The original <paramref name="exception"/> is always preserved on <see cref="Exception.InnerException"/>
    ///     so diagnostic fidelity (trailers, status details) is never lost.
    /// </returns>
    /// <remarks>
    ///     The table is intentionally aligned with <see cref="Map"/> — every code returned by
    ///     <see cref="Map"/> has a non-degenerate reverse entry here. <see cref="StatusCode.Cancelled"/>
    ///     is the exception: it maps to <see cref="OperationCanceledException"/>, but the two sides
    ///     of the mapping are still consistent because <see cref="Map"/> recognises
    ///     <see cref="OperationCanceledException"/> as cancellation. <see cref="StatusCode.AlreadyExists"/> comes
    ///     back as the original <see cref="RpcException"/>: the stream id <c>ExistingStreamIdCollisionException</c>
    ///     needs does not cross the hop.
    /// </remarks>
    public static Exception MapToException(RpcException exception)
    {
        ArgumentNullException.ThrowIfNull(exception);

        var message = exception.Status.Detail;

        return exception.StatusCode switch
        {
            StatusCode.Cancelled => new OperationCanceledException(message, exception),
            StatusCode.DeadlineExceeded => new TimeoutException(message, exception),
            StatusCode.InvalidArgument => new ArgumentException(message, exception),
            StatusCode.NotFound => new KeyNotFoundException(message, exception),
            StatusCode.PermissionDenied => new UnauthorizedAccessException(message, exception),
            StatusCode.Unauthenticated => new UnauthorizedAccessException(message, exception),
            StatusCode.FailedPrecondition => new InvalidOperationException(message, exception),
            StatusCode.Aborted => new ConcurrencyException(message ?? exception.Message, exception),
            StatusCode.Unimplemented => new NotImplementedException(message, exception),
            _ => exception
        };
    }
}
