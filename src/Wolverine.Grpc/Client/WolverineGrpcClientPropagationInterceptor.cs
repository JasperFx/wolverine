using Grpc.Core;
using Grpc.Core.Interceptors;
using Microsoft.Extensions.Options;
using Wolverine.Runtime;

namespace Wolverine.Grpc.Client;

/// <summary>
///     Client-side gRPC <see cref="Interceptor"/> that stamps Wolverine envelope identity headers
///     (<c>correlation-id</c>, <c>tenant-id</c>, <c>parent-id</c>, <c>conversation-id</c>,
///     <c>id</c>) onto outgoing calls when an <see cref="IMessageContext"/> is resolvable
///     from the current DI scope.
/// </summary>
/// <remarks>
///     <para>
///         Registered automatically for every typed client created via
///         <see cref="WolverineGrpcClientExtensions.AddWolverineGrpcClient{T}(Microsoft.Extensions.DependencyInjection.IServiceCollection,System.Action{WolverineGrpcClientOptions}?)"/>.
///         Symmetric to how <see cref="Wolverine.Transports.EnvelopeMapper{TIncoming,TOutgoing}"/>
///         propagates the same fields across every other Wolverine transport — the wire vocabulary
///         (kebab-case keys from <see cref="EnvelopeConstants"/>) is identical.
///     </para>
///     <para>
///         Outside a handler there is no envelope, so only <c>correlation-id</c> and
///         <c>tenant-id</c> are stamped, and only <c>correlation-id</c> when a singleton holds the
///         client. This interceptor no-ops only when Wolverine is not registered, so no
///         <see cref="IMessageContext"/> resolves. It never overwrites a header
///         the caller has already set via the call's <see cref="Metadata"/>.
///     </para>
/// </remarks>
public sealed class WolverineGrpcClientPropagationInterceptor : Interceptor
{
    private readonly IServiceProvider _services;
    private readonly IOptionsMonitor<WolverineGrpcClientOptions> _options;
    private readonly string _name;

    public WolverineGrpcClientPropagationInterceptor(
        IServiceProvider services,
        IOptionsMonitor<WolverineGrpcClientOptions> options,
        string name)
    {
        _services = services;
        _options = options;
        _name = name;
    }

    public override TResponse BlockingUnaryCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        BlockingUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        return continuation(request, Propagate(context));
    }

    public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncUnaryCallContinuation<TRequest, TResponse> continuation)
    {
        return continuation(request, Propagate(context));
    }

    public override AsyncServerStreamingCall<TResponse> AsyncServerStreamingCall<TRequest, TResponse>(
        TRequest request,
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncServerStreamingCallContinuation<TRequest, TResponse> continuation)
    {
        return continuation(request, Propagate(context));
    }

    public override AsyncClientStreamingCall<TRequest, TResponse> AsyncClientStreamingCall<TRequest, TResponse>(
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncClientStreamingCallContinuation<TRequest, TResponse> continuation)
    {
        return continuation(Propagate(context));
    }

    public override AsyncDuplexStreamingCall<TRequest, TResponse> AsyncDuplexStreamingCall<TRequest, TResponse>(
        ClientInterceptorContext<TRequest, TResponse> context,
        AsyncDuplexStreamingCallContinuation<TRequest, TResponse> continuation)
    {
        return continuation(Propagate(context));
    }

    private ClientInterceptorContext<TRequest, TResponse> Propagate<TRequest, TResponse>(
        ClientInterceptorContext<TRequest, TResponse> context)
        where TRequest : class
        where TResponse : class
    {
        var opts = _options.Get(_name);
        if (!opts.PropagateEnvelopeHeaders)
        {
            return context;
        }

        var ctx = findMessageContext();
        if (ctx == null)
        {
            return context;
        }

        var existing = context.Options.Headers;
        var headers = existing ?? new Metadata();
        var stamped = false;

        stamped |= TryStamp(headers, EnvelopeConstants.CorrelationIdKey, ctx.CorrelationId);
        stamped |= TryStamp(headers, EnvelopeConstants.TenantIdKey, ctx.TenantId);

        if (ctx.Envelope is { } envelope)
        {
            stamped |= TryStamp(headers, EnvelopeConstants.IdKey, envelope.Id.ToString());
            stamped |= TryStamp(headers, EnvelopeConstants.ParentIdKey, envelope.ParentId);
            stamped |= TryStamp(headers, EnvelopeConstants.ConversationIdKey,
                envelope.ConversationId == Guid.Empty ? null : envelope.ConversationId.ToString());
        }

        // When existing headers were present we mutated them in place — nothing to rewrite.
        // Only reconstruct the CallOptions when we allocated a fresh Metadata and actually used it.
        if (existing != null || !stamped)
        {
            return context;
        }

        return new ClientInterceptorContext<TRequest, TResponse>(
            context.Method,
            context.Host,
            context.Options.WithHeaders(headers));
    }

    // GH-7073: a client held by a singleton, such as a BackgroundService, comes from the root provider. IMessageContext is
    // scoped, so the root provider refuses to resolve it when scopes are validated, and otherwise hands every call the same
    // one, with the ids of the first. Such a call belongs to no scope, so it gets a context of its own
    private IMessageContext? findMessageContext()
    {
        if (_services.GetService(typeof(IWolverineRuntime)) is IWolverineRuntime runtime
            && ReferenceEquals(runtime.Services, _services))
        {
            return new MessageBus(runtime);
        }

        // Null when Wolverine is not registered
        return _services.GetService(typeof(IMessageContext)) as IMessageContext;
    }

    private static bool TryStamp(Metadata headers, string key, string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        // Per-call overrides win — never clobber a header the caller already set.
        foreach (var entry in headers)
        {
            if (string.Equals(entry.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        headers.Add(key, value);
        return true;
    }
}
