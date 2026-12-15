using System.Text.Json;
using System.Text.RegularExpressions;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.ErrorHandling;
using Wolverine.Http.Runtime;
using Wolverine.Runtime;
using Wolverine.Configuration;

namespace Wolverine.Http;

/// <summary>
///     GH-6575. The failed request an <see cref="IHttpContinuationSource" /> answers for.
/// </summary>
/// <param name="HttpContext">The request</param>
/// <param name="Exception">The exception that escaped the endpoint on its last attempt</param>
/// <param name="Chain">The endpoint</param>
/// <param name="Attempts">How many times the request was attempted</param>
public sealed record HttpFailure(HttpContext HttpContext, Exception Exception, HttpChain Chain, int Attempts);

/// <summary>
///     GH-6575. An error policy action with a meaning for an HTTP endpoint: it answers a failed request with an
///     <see cref="IResult" />, which can do work of its own first (<c>DeferToMessage()</c> sends the request on as a
///     durable message, then answers 202). Plug one in with <c>OnException&lt;T&gt;().ContinueWith(source)</c>. On a
///     message handler, where it has no meaning, it moves the message to the error queue.
/// </summary>
public interface IHttpContinuationSource : IContinuationSource
{
    /// <summary>
    ///     The response to the failed request
    /// </summary>
    IResult BuildResponse(HttpFailure failure);

    /// <summary>
    ///     Add the responses this action can answer with to the endpoint's OpenAPI metadata. Called once, when the
    ///     endpoints are discovered.
    /// </summary>
    void DescribeResponses(HttpChain chain);

    /// <summary>
    ///     Check, at startup and once the message handlers are known, that this action can answer for the endpoint.
    ///     Return why it cannot, or null.
    /// </summary>
    string? CannotApplyTo(HttpChain chain, IWolverineRuntime runtime);
}

/// <summary>
///     GH-6575. A convenient base class for an <see cref="IHttpContinuationSource" />
/// </summary>
public abstract class HttpContinuationSource : IHttpContinuationSource
{
    public abstract string Description { get; }

    /// <summary>
    ///     A message handler has no request to answer, so the message is moved to the error queue
    /// </summary>
    public IContinuation Build(Exception ex, Envelope envelope) => new MoveToErrorQueue(ex);

    public abstract IResult BuildResponse(HttpFailure failure);

    public virtual void DescribeResponses(HttpChain chain)
    {
    }

    public virtual string? CannotApplyTo(HttpChain chain, IWolverineRuntime runtime) => null;

    public override string ToString() => Description;
}

/// <summary>
///     GH-6575. <c>RespondWithProblemDetails()</c>: answer with a <see cref="ProblemDetails" /> of the given status
/// </summary>
internal sealed class ProblemDetailsContinuationSource : HttpContinuationSource
{
    private readonly int _statusCode;
    private readonly Func<Exception, ProblemDetails>? _build;

    public ProblemDetailsContinuationSource(int statusCode, Func<Exception, ProblemDetails>? build)
    {
        _statusCode = statusCode;
        _build = build;
    }

    public override string Description => $"Respond with a {_statusCode} ProblemDetails";

    public override IResult BuildResponse(HttpFailure failure)
    {
        var problem = _build?.Invoke(failure.Exception) ?? new ProblemDetails
        {
            Title = ReasonPhrases.For(_statusCode),
            Detail = WolverineErrorReference.MessageForClients(failure.Exception)
        };

        problem.Status ??= _statusCode;
        return Results.Problem(problem);
    }

    public override void DescribeResponses(HttpChain chain)
    {
        chain.Metadata.Produces<ProblemDetails>(_statusCode, "application/problem+json");
    }
}

/// <summary>
///     GH-6575. <c>RespondWith&lt;TResult&gt;()</c>: answer with a typed result that describes itself to OpenAPI
/// </summary>
internal sealed class TypedResultContinuationSource<TResult> : HttpContinuationSource
    where TResult : IResult, IEndpointMetadataProvider
{
    private readonly Func<Exception, TResult> _build;

    public TypedResultContinuationSource(Func<Exception, TResult> build)
    {
        _build = build;
    }

    public override string Description => $"Respond with {typeof(TResult).ShortNameInCode()}";

    public override IResult BuildResponse(HttpFailure failure) => _build(failure.Exception);

    public override void DescribeResponses(HttpChain chain)
    {
        var method = chain.Method.Method;
        chain.Metadata.Add(builder => TResult.PopulateMetadata(method, builder));
    }
}

/// <summary>
///     GH-6575. <c>DeferToMessage()</c>: hand the request to a durable local queue as a message, and answer 202
///     Accepted with a <c>Location</c> header. From there the message handler's own error policies take over.
/// </summary>
public sealed partial class DeferToMessageSource : HttpContinuationSource
{
    /// <summary>The description of the 202 in OpenAPI</summary>
    public const string AcceptedDescription =
        "Accepted: the request could not be completed right away, so it was handed to a durable message to finish. The Location header says where to look for the outcome.";

    private readonly Type? _requestType;
    private readonly Type? _messageType;
    private readonly Func<object, HttpContext, object>? _toMessage;
    private readonly Func<object, HttpContext, string>? _location;
    private readonly string? _locationTemplate;

    /// <summary>The request body becomes the message</summary>
    public DeferToMessageSource(string? locationTemplate = null)
    {
        _locationTemplate = locationTemplate;
    }

    /// <summary>The request body becomes the message</summary>
    public DeferToMessageSource(Func<object, HttpContext, string> location)
    {
        _location = location;
    }

    internal DeferToMessageSource(Type requestType, Type messageType, Func<object, HttpContext, object> toMessage,
        Func<object, HttpContext, string>? location, string? locationTemplate)
    {
        _requestType = requestType;
        _messageType = messageType;
        _toMessage = toMessage;
        _location = location;
        _locationTemplate = locationTemplate;
    }

    public override string Description => _messageType == null
        ? "Defer the request to a durable message"
        : $"Defer the request to a durable {_messageType.ShortNameInCode()} message";

    /// <summary>
    ///     The message type the request becomes on this endpoint
    /// </summary>
    public Type? MessageTypeFor(HttpChain chain) => _messageType ?? (chain.HasRequestType ? chain.RequestType : null);

    public override void DescribeResponses(HttpChain chain)
    {
        chain.Metadata.WithMetadata(new ProducesResponseTypeMetadata(StatusCodes.Status202Accepted, typeof(void))
        {
            Description = AcceptedDescription
        });
        chain.Metadata.WithMetadata(new DeferredToMessageMetadata());
    }

    /// <summary>
    ///     The checks that do not need the message handlers: the endpoint has a JSON request body to send on, of the
    ///     type the conversion takes
    /// </summary>
    internal string? CannotApplyStatically(HttpChain chain)
    {
        if (!chain.HasRequestType || chain.IsFormData)
        {
            return "the endpoint has no JSON request body to send on as the message";
        }

        if (_requestType != null && !chain.RequestType!.CanBeCastTo(_requestType))
        {
            return
                $"the endpoint's request body is a {chain.RequestType!.ShortNameInCode()}, but the conversion to the message takes a {_requestType.ShortNameInCode()}";
        }

        return null;
    }

    public override string? CannotApplyTo(HttpChain chain, IWolverineRuntime runtime)
    {
        var problem = CannotApplyStatically(chain);
        if (problem != null) return problem;

        var mode = runtime.Options.Durability.Mode;
        if (mode is DurabilityMode.MediatorOnly or DurabilityMode.Serverless or DurabilityMode.ServerlessWithOutbox)
        {
            return $"Wolverine runs in DurabilityMode.{mode}, which has no durable local queues";
        }

        var messageType = MessageTypeFor(chain)!;
        if (!runtime.Options.HandlerGraph.CanHandle(messageType))
        {
            return $"there is no message handler for {messageType.FullNameInCode()}";
        }

        var queue = runtime.Endpoints.LocalQueueForMessageType(messageType);
        if (queue == null)
        {
            return $"{messageType.FullNameInCode()} is not routed to a local queue";
        }

        if (queue.Mode != EndpointMode.Durable)
        {
            return
                $"{messageType.FullNameInCode()} is handled on the local queue '{queue.EndpointName}', which is not durable, so a deferred request could be lost. Make it durable with opts.LocalQueueFor<T>().UseDurableInbox() or opts.Policies.UseDurableLocalQueues()";
        }

        return null;
    }

    public override IResult BuildResponse(HttpFailure failure) => new DeferToMessageResult(this, failure);

    internal async Task<(object Message, string Location)> DeferAsync(HttpFailure failure)
    {
        var context = failure.HttpContext;
        var chain = failure.Chain;
        var request = await readRequestBodyAgainAsync(context, chain).ConfigureAwait(false);
        var message = _toMessage == null ? request : _toMessage(request, context);

        var runtime = context.RequestServices.GetRequiredService<IWolverineRuntime>();
        var options = context.RequestServices.GetRequiredService<WolverineHttpOptions>();

        var messaging = new MessageContext(runtime);
        RequestIdMiddleware.Apply(context, messaging);
        UserNameMiddleware.Apply(context, messaging);
        var tenantId = await options.TryDetectTenantId(context).ConfigureAwait(false);
        if (tenantId != null) messaging.TenantId = tenantId;

        var queue = runtime.Endpoints.LocalQueueForMessageType(message.GetType()) ?? throw new InvalidOperationException(
            $"{message.GetType().FullNameInCode()} is not routed to a local queue");

        await messaging.EndpointFor(queue.Uri).SendAsync(message).ConfigureAwait(false);
        await messaging.FlushOutgoingMessagesAsync().ConfigureAwait(false);

        return (message, locationFor(message, context));
    }

    private string locationFor(object message, HttpContext context)
    {
        if (_location != null) return _location(message, context);

        if (_locationTemplate != null)
        {
            return routeValues().Replace(_locationTemplate, match =>
                context.Request.RouteValues.TryGetValue(match.Groups[1].Value, out var value)
                    ? Uri.EscapeDataString(value?.ToString() ?? string.Empty)
                    : match.Value);
        }

        return $"{context.Request.PathBase}{context.Request.Path}";
    }

    private static async Task<object> readRequestBodyAgainAsync(HttpContext context, HttpChain chain)
    {
        var body = context.Request.Body;
        if (body.CanSeek) body.Position = 0;

        var json = chain.JsonSerializerOptions ??
                   context.RequestServices.GetRequiredService<WolverineHttpOptions>().JsonSerializerOptions.Value;

        return await JsonSerializer.DeserializeAsync(body, chain.RequestType!, json, context.RequestAborted)
                   .ConfigureAwait(false)
               ?? throw new InvalidOperationException(
                   $"The request body of {chain.RoutePattern?.RawText} could not be read again to defer it to a message");
    }

    [GeneratedRegex("\\{([^}:?]+)[^}]*\\}")]
    private static partial Regex routeValues();

    private sealed class DeferToMessageResult(DeferToMessageSource source, HttpFailure failure) : IResult
    {
        public async Task ExecuteAsync(HttpContext httpContext)
        {
            var (_, location) = await source.DeferAsync(failure).ConfigureAwait(false);

            httpContext.Response.StatusCode = StatusCodes.Status202Accepted;
            httpContext.Response.Headers.Location = location;
        }
    }
}

/// <summary>
///     GH-6575. Marks an endpoint whose 202 response is a request deferred to a durable message, so the OpenAPI
///     description can add its <c>Location</c> header
/// </summary>
public sealed class DeferredToMessageMetadata;

/// <summary>
///     GH-6575. The HTTP actions of the shared <c>OnException()</c> error policy grammar
/// </summary>
public static class HttpFailureActionExtensions
{
    /// <summary>
    ///     Answer the failed request with a <see cref="ProblemDetails" /> of this status code, built by
    ///     <paramref name="build" /> or a default one. The status is part of the endpoint's OpenAPI description.
    /// </summary>
    public static IAdditionalActions RespondWithProblemDetails(this IFailureActions actions, int statusCode,
        Func<Exception, ProblemDetails>? build = null)
    {
        return actions.ContinueWith(new ProblemDetailsContinuationSource(statusCode, build));
    }

    /// <summary>
    ///     Answer the failed request with a typed result, such as <c>TypedResults.Conflict(...)</c>. The result type
    ///     describes its responses to OpenAPI itself.
    /// </summary>
    public static IAdditionalActions RespondWith<TResult>(this IFailureActions actions, Func<Exception, TResult> build)
        where TResult : IResult, IEndpointMetadataProvider
    {
        return actions.ContinueWith(new TypedResultContinuationSource<TResult>(build));
    }

    /// <summary>
    ///     Hand the request to a durable local queue as a message, its request body being the message, and answer 202
    ///     Accepted. The message handler's own error policies take it from there. Only for an endpoint's own policies:
    ///     startup checks that the request body has a message handler on a durable local queue.
    /// </summary>
    /// <param name="location">
    ///     The <c>Location</c> header of the 202. Route values in braces are filled in from the request, such as
    ///     <c>/api/classes/{classId}</c>. Defaults to the request's own path.
    /// </param>
    public static IAdditionalActions DeferToMessage(this IFailureActions actions, string? location = null)
    {
        return actions.ContinueWith(new DeferToMessageSource(location));
    }

    /// <summary>
    ///     Hand the request to a durable local queue as the message <paramref name="toMessage" /> builds from the request
    ///     body, and answer 202 Accepted. The message handler's own error policies take it from there. Only for an
    ///     endpoint's own policies: startup checks that the message has a handler on a durable local queue.
    /// </summary>
    /// <param name="location">
    ///     The <c>Location</c> header of the 202. Route values in braces are filled in from the request. Defaults to the
    ///     request's own path.
    /// </param>
    public static IAdditionalActions DeferToMessage<TRequest, TMessage>(this IFailureActions actions,
        Func<TRequest, HttpContext, TMessage> toMessage, string? location = null) where TMessage : notnull
    {
        return actions.ContinueWith(new DeferToMessageSource(typeof(TRequest), typeof(TMessage),
            (request, context) => toMessage((TRequest)request, context), null, location));
    }

    /// <summary>
    ///     As <see cref="DeferToMessage{TRequest,TMessage}(IFailureActions,Func{TRequest,HttpContext,TMessage},string?)" />,
    ///     with the <c>Location</c> header built from the message
    /// </summary>
    public static IAdditionalActions DeferToMessage<TRequest, TMessage>(this IFailureActions actions,
        Func<TRequest, HttpContext, TMessage> toMessage, Func<TMessage, HttpContext, string> location)
        where TMessage : notnull
    {
        return actions.ContinueWith(new DeferToMessageSource(typeof(TRequest), typeof(TMessage),
            (request, context) => toMessage((TRequest)request, context),
            (message, context) => location((TMessage)message, context), null));
    }
}

/// <summary>
///     GH-6575. On an HTTP endpoint: when the exception type escapes the endpoint, and any retries its
///     other error policy attributes declare (such as <c>[RetryNow]</c>) are used up, hand the request to a durable
///     local queue as a message and answer 202 Accepted. The request body is the message. Applied after the endpoint's
///     other error policy attributes, whatever order they are written in.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = true)]
public sealed class DeferToMessageOnAttribute : Attribute
{
    public DeferToMessageOnAttribute(Type exceptionType)
    {
        ExceptionType = exceptionType;
    }

    public Type ExceptionType { get; }

    /// <summary>
    ///     The <c>Location</c> header of the 202. Route values in braces are filled in from the request, such as
    ///     <c>/api/classes/{classId}</c>. Defaults to the request's own path.
    /// </summary>
    public string? Location { get; set; }

    internal void Configure(IWithFailurePolicies chain)
    {
        chain.OnExceptionOfType(ExceptionType).DeferToMessage(Location);
    }
}

internal static class ReasonPhrases
{
    public static string For(int statusCode) =>
        Microsoft.AspNetCore.WebUtilities.ReasonPhrases.GetReasonPhrase(statusCode) is { Length: > 0 } phrase
            ? phrase
            : "Error";
}
