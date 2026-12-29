using Google.Rpc;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using JasperFx.Core.Reflection;
using Wolverine.Runtime;
using Status = Google.Rpc.Status;

namespace Wolverine.Grpc;

/// <summary>
///     Server-side gRPC interceptor that translates .NET exceptions thrown inside Wolverine-backed
///     gRPC service methods into <see cref="RpcException"/>s. Registered automatically by
///     <see cref="WolverineGrpcExtensions.AddWolverineGrpc(Microsoft.Extensions.DependencyInjection.IServiceCollection)"/>.
/// </summary>
/// <remarks>
///     <para>
///         Two translation layers compose, in order:
///         <list type="number">
///             <item>
///                 Registered <see cref="IGrpcStatusDetailsProvider"/>s are consulted in DI
///                 order. The first non-null <see cref="Google.Rpc.Status"/> wins and is emitted
///                 via <see cref="Grpc.Core.StatusProtoExtensions.ToRpcException(Status)"/> —
///                 packing any detail payloads into the <c>grpc-status-details-bin</c> trailer.
///             </item>
///             <item>
///                 If every provider returns null (or none are registered), the default
///                 <see cref="WolverineGrpcExceptionMapper"/> table maps the exception to a bare
///                 <see cref="StatusCode"/> per AIP-193 §3.11. This preserves the pre-M11 behaviour
///                 when rich details are not opted in.
///             </item>
///         </list>
///     </para>
///     <para>
///         Applies to both code-first (protobuf-net.Grpc) and proto-first (Grpc.Tools) services,
///         since both route through the same ASP.NET Core gRPC pipeline. All four kinds of RPC are
///         intercepted. In a stream, the client can have received items before the status, which
///         always comes last, in the trailers.
///     </para>
/// </remarks>
public sealed class WolverineGrpcExceptionInterceptor : Interceptor
{
    private readonly ILogger<WolverineGrpcExceptionInterceptor> _logger;
    private readonly WolverineGrpcOptions _options;

    public WolverineGrpcExceptionInterceptor(
        ILogger<WolverineGrpcExceptionInterceptor> logger,
        WolverineGrpcOptions options)
    {
        _logger = logger;
        _options = options;
    }

    public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(
        TRequest request,
        ServerCallContext context,
        UnaryServerMethod<TRequest, TResponse> continuation)
    {
        // GH-6759. Observed so that a null response can say whether a [Deduplicated] handler discarded this request
        var observation = InlineInvocationObservation.Observe(request);

        TResponse response;
        try
        {
            response = await continuation(request, context);
        }
        catch (Exception ex) when (ex is not RpcException)
        {
            throw Translate(ex, context, typeof(TRequest));
        }

        return response ?? throw noResponse<TRequest, TResponse>(context, observation.DiscardedAsDuplicate);
    }

    public override async Task<TResponse> ClientStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        ServerCallContext context,
        ClientStreamingServerMethod<TRequest, TResponse> continuation)
    {
        TResponse response;
        try
        {
            response = await continuation(requestStream, context);
        }
        catch (Exception ex) when (ex is not RpcException)
        {
            throw Translate(ex, context, typeof(TRequest));
        }

        return response ?? throw noResponse<TRequest, TResponse>(context, false);
    }

    public override async Task ServerStreamingServerHandler<TRequest, TResponse>(
        TRequest request,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        ServerStreamingServerMethod<TRequest, TResponse> continuation)
    {
        try
        {
            await continuation(request, responseStream, context);
        }
        catch (Exception ex) when (ex is not RpcException)
        {
            throw Translate(ex, context, typeof(TRequest));
        }
    }

    public override async Task DuplexStreamingServerHandler<TRequest, TResponse>(
        IAsyncStreamReader<TRequest> requestStream,
        IServerStreamWriter<TResponse> responseStream,
        ServerCallContext context,
        DuplexStreamingServerMethod<TRequest, TResponse> continuation)
    {
        try
        {
            await continuation(requestStream, responseStream, context);
        }
        catch (Exception ex) when (ex is not RpcException)
        {
            throw Translate(ex, context, typeof(TRequest));
        }
    }

    /// <summary>
    ///     GH-6759. A service method that returns null, as the generated shim does when <c>InvokeAsync&lt;T&gt;()</c>
    ///     gets no response, used to reach the caller as grpc-dotnet's <c>Cancelled: No message returned from
    ///     method.</c>, though the handler had run and its work was committed. A client that retries a cancelled call
    ///     would do the work again. A discarded <c>[Deduplicated]</c> repeat answers <c>AlreadyExists</c>, as a
    ///     <c>[Deduplicated]</c> gRPC method does; any other null is <c>Internal</c>, the contract's response was never
    ///     produced.
    /// </summary>
    private RpcException noResponse<TRequest, TResponse>(ServerCallContext context, bool discardedAsDuplicate)
    {
        var requestType = typeof(TRequest).FullNameInCode();
        var responseType = typeof(TResponse).FullNameInCode();

        if (discardedAsDuplicate)
        {
            _logger.LogInformation(
                "{Method} answered AlreadyExists: a [Deduplicated] handler discarded the {RequestType} request as a duplicate, so there is no {ResponseType} response",
                context.Method, requestType, responseType);

            return new RpcException(new global::Grpc.Core.Status(StatusCode.AlreadyExists,
                $"This {requestType} request is a duplicate of one that was already handled, so it was discarded and there is no {responseType} response. Do not retry it."));
        }

        _logger.LogWarning(
            "{Method} answered Internal: the handling of the {RequestType} request gave no {ResponseType} response",
            context.Method, requestType, responseType);

        return new RpcException(new global::Grpc.Core.Status(StatusCode.Internal,
            $"The {requestType} request was handled, but no {responseType} response was returned. Its work may have been done, so do not retry it blindly. A Wolverine handler behind a gRPC method must return the response type (or add it to its OutgoingMessages)."));
    }

    private RpcException Translate(Exception exception, ServerCallContext context, Type requestType)
    {
        // GH-7054. A caller that cancels its own call, which is how a client normally ends a server stream, is not a
        // failure of the service. Logged at Debug and without the exception, so a service with many clients that come
        // and go doesn't bury a real failure among their stack traces. The caller is gone, so no status detail is built
        if (exception is OperationCanceledException && context.CancellationToken.IsCancellationRequested)
        {
            var cancelled = WolverineGrpcExceptionMapper.ToRpcException(exception);
            _logger.LogDebug("{Method} ended because its caller cancelled the call (gRPC status {StatusCode})",
                context.Method, cancelled.StatusCode);
            return cancelled;
        }

        var richStatus = TryBuildRichStatus(exception, context);
        if (richStatus != null)
        {
            _logger.LogWarning(
                exception,
                "Mapped {ExceptionType} thrown by {Method} to rich gRPC status {Code} with {DetailCount} detail(s)",
                exception.GetType().FullName,
                context.Method,
                (Code)richStatus.Code,
                richStatus.Details.Count);
            return richStatus.ToRpcException();
        }

        var userCode = _options.TryMapException(exception);
        if (userCode.HasValue)
        {
            var rpc = new RpcException(new global::Grpc.Core.Status(userCode.Value, WolverineGrpcExceptionMapper.DetailForClients(exception)));
            if (!logFailedAsk(exception, context, requestType, userCode.Value))
            {
                _logger.LogWarning(
                    exception,
                    "Mapped {ExceptionType} thrown by {Method} to gRPC status {StatusCode} (user-configured mapping)",
                    exception.GetType().FullName,
                    context.Method,
                    userCode.Value);
            }

            return rpc;
        }

        var mapped = WolverineGrpcExceptionMapper.ToRpcException(exception);
        if (!logFailedAsk(exception, context, requestType, mapped.StatusCode))
        {
            _logger.LogWarning(
                exception,
                "Mapped {ExceptionType} thrown by {Method} to gRPC status {StatusCode}",
                exception.GetType().FullName,
                context.Method,
                mapped.StatusCode);
        }

        return mapped;
    }

    /// <summary>
    ///     GH-7047. A failed actor ask answers with <see cref="Wolverine.Actors.ActorAskFailedException.DetailForClients" />,
    ///     not the handler's failure, so the failure is logged here, at Error, with the actor, the message type and the
    ///     trace id. The handler's own exception is logged where it ran, by the node that owns the actor
    /// </summary>
    private bool logFailedAsk(Exception exception, ServerCallContext context, Type requestType, StatusCode code)
    {
        if (exception is not Wolverine.Actors.ActorAskFailedException failed) return false;

        var httpContext = context.GetHttpContext();
        _logger.LogError(
            failed,
            "The ask of {MessageType} to actor {Actor} from {Method} failed in the actor's handler; answered gRPC status {StatusCode} with traceId {TraceId}",
            requestType.FullNameInCode(),
            failed.Actor ?? "(unknown)",
            context.Method,
            code,
            System.Diagnostics.Activity.Current?.Id ?? httpContext.TraceIdentifier);

        return true;
    }

    private static Status? TryBuildRichStatus(Exception exception, ServerCallContext context)
    {
        var services = context.GetHttpContext().RequestServices;
        var providers = services.GetServices<IGrpcStatusDetailsProvider>();
        foreach (var provider in providers)
        {
            var status = provider.BuildStatus(exception, context);
            if (status != null) return status;
        }

        return null;
    }
}
