using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Wolverine.Actors;

namespace Wolverine.Http;

/// <summary>
///     GH-6284. Where a long-running operation started over HTTP stands, as its generated status endpoint reports it
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter<OperationState>))]
public enum OperationState
{
    /// <summary>Still running. The status endpoint answers 200 with a <c>Retry-After</c> header</summary>
    Running,

    /// <summary>Finished. The status endpoint answers 200 with the result in its body</summary>
    Completed,

    /// <summary>Failed. The status endpoint answers with the operation's <see cref="ProblemDetails" /></summary>
    Failed
}

/// <summary>
///     GH-6284. Implemented by a saga or an actor started from an HTTP endpoint that returns
///     <see cref="AcceptedOperation{TOperation}" />, to say how its state maps to the answers of the status endpoint
///     Wolverine generates for it. Nothing is inferred from the saga's methods: what this reports is what the status
///     endpoint answers.
/// </summary>
/// <remarks>
///     The status endpoint reads the saga from its storage. A saga that backs a status endpoint keeps its completed
///     instances for <see cref="WolverineHttpOptions.OperationStatusRetention" /> (one day by default) after it calls
///     <c>MarkCompleted()</c>, unless it sets its own retention with <c>[RetainWhenCompleted]</c> or
///     <c>opts.Policies.RetainCompletedSagas()</c>, so the status endpoint still reports its result or problem. A
///     completed saga is reported as completed even if it still says it is running. Once the saga is deleted, or if its
///     storage cannot keep completed sagas (sagas kept in memory), the status endpoint answers 404. An actor that does
///     not implement this interface reports the progress of its long-running step (<see cref="ActorProgress" />).
/// </remarks>
/// <typeparam name="TResult">The result of the operation, written in the status endpoint's body</typeparam>
public interface IOperationStatus<out TResult>
{
    /// <summary>Running, Completed or Failed</summary>
    OperationState Status { get; }

    /// <summary>
    ///     The result of a completed operation. While the operation runs, anything a client may read as progress, or
    ///     null. Written in the body of the status endpoint as <c>result</c>
    /// </summary>
    TResult? Result { get; }

    /// <summary>
    ///     What went wrong when <see cref="Status" /> is <see cref="OperationState.Failed" />. The status endpoint
    ///     answers with this problem and its <see cref="ProblemDetails.Status" />, 500 when that is not set. A failed
    ///     operation with no problem is answered with a plain 500 problem
    /// </summary>
    ProblemDetails? Problem { get; }
}

/// <summary>
///     GH-6284. The body of a generated status endpoint while the operation runs and once it has completed
/// </summary>
/// <param name="Status">Running or Completed</param>
/// <param name="Result">The result of the operation, or what it reports while it runs</param>
public sealed record OperationStatusResponse<TResult>(OperationState Status, TResult? Result);

/// <summary>
///     GH-6284. Return this from an HTTP endpoint that starts a saga or an actor to answer 202 Accepted with a
///     <c>Location</c> header pointing at the status endpoint Wolverine generates for <typeparamref name="TOperation" />.
///     The status endpoint is <c>GET {this endpoint's route}/{id}/status</c> unless the endpoint says otherwise with
///     <see cref="OperationStatusEndpointAttribute" />.
/// </summary>
/// <remarks>
///     <typeparamref name="TOperation" /> is a saga that implements <see cref="IOperationStatus{TResult}" />, or an
///     actor, which reports the progress of its long-running step unless it implements that interface itself. The
///     endpoint still starts the saga or the actor itself, by returning the new saga or the actor's starting message.
/// </remarks>
/// <typeparam name="TOperation">The saga or actor type the endpoint starts</typeparam>
public record AcceptedOperation<TOperation> : AcceptResponse, IHttpAware
{
    private string _url = string.Empty;

    /// <param name="id">
    ///     The identity of the saga or actor that was started, written into the status endpoint's route. A strong
    ///     typed identity is written as its <c>Value</c>
    /// </param>
    public AcceptedOperation(object id) : base(string.Empty)
    {
        ArgumentNullException.ThrowIfNull(id);
        Id = ActorIdentity.IdToString(id);
    }

    /// <summary>The identity of the saga or actor, as it appears in the status endpoint's route</summary>
    public string Id { get; }

    /// <summary>The URL of the status endpoint, also written as the <c>Location</c> header</summary>
    public override string Url
    {
        get => _url;
        init => _url = value;
    }

    void IHttpAware.Apply(HttpContext context)
    {
        var link = context.GetEndpoint()?.Metadata.GetMetadata<OperationStatusLink>() ?? throw new InvalidOperationException(
            $"{GetType().Name} was returned from an endpoint that Wolverine did not generate a status endpoint for. Return it from a Wolverine HTTP endpoint method, as its response or the first item of a tuple");

        _url = link.UrlFor(Id, context);
        context.Response.Headers.Location = _url;
        context.Response.StatusCode = StatusCodes.Status202Accepted;
    }
}

/// <summary>
///     GH-6284. Configures the status endpoint Wolverine generates for an endpoint that returns
///     <see cref="AcceptedOperation{TOperation}" />
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OperationStatusEndpointAttribute : Attribute
{
    public OperationStatusEndpointAttribute()
    {
    }

    /// <param name="route">
    ///     The route of the status endpoint in place of <c>{starting route}/{id}/status</c>. It must have an
    ///     <c>{id}</c> parameter, and any other parameter must also be in the starting route. A route prefix that
    ///     applies to the starting endpoint applies to it too
    /// </param>
    public OperationStatusEndpointAttribute([StringSyntax("Route")] string route)
    {
        Route = route;
    }

    /// <summary>The route of the status endpoint, or null for the default</summary>
    public string? Route { get; }

    /// <summary>The <c>Retry-After</c> header, in seconds, while the operation is running. 5 by default</summary>
    public int RetryAfterSeconds { get; set; } = OperationStatusSettings.DefaultRetryAfterSeconds;

    /// <summary>
    ///     Whether the status endpoint takes the authorization of the starting endpoint: its <c>[Authorize]</c> and
    ///     <c>[AllowAnonymous]</c>, policies and requirements. True by default
    /// </summary>
    public bool InheritAuthorization { get; set; } = true;
}

/// <summary>
///     GH-6284. Endpoint metadata of a generated status endpoint
/// </summary>
internal sealed class OperationStatusSettings
{
    public const int DefaultRetryAfterSeconds = 5;

    public OperationStatusSettings(int retryAfterSeconds)
    {
        RetryAfter = retryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    public string RetryAfter { get; }
}

/// <summary>
///     GH-6284. Endpoint metadata of a starting endpoint: builds the URL of its status endpoint
/// </summary>
internal sealed class OperationStatusLink
{
    public const string IdParameter = "id";

    public OperationStatusLink(HttpChain statusChain)
    {
        StatusChain = statusChain;
    }

    public HttpChain StatusChain { get; }

    // Read from the status chain when the first request comes, after every policy had its say about the route
    private RoutePattern Pattern => StatusChain.RoutePattern!;

    public string UrlFor(string id, HttpContext context)
    {
        var builder = new StringBuilder(context.Request.PathBase.Value);
        foreach (var segment in Pattern.PathSegments)
        {
            builder.Append('/');
            foreach (var part in segment.Parts)
            {
                switch (part)
                {
                    case RoutePatternLiteralPart literal:
                        builder.Append(literal.Content);
                        break;
                    case RoutePatternSeparatorPart separator:
                        builder.Append(separator.Content);
                        break;
                    case RoutePatternParameterPart parameter:
                        var value = parameter.Name == IdParameter
                            ? id
                            : Convert.ToString(context.Request.RouteValues[parameter.Name],
                                System.Globalization.CultureInfo.InvariantCulture);

                        if (value == null)
                        {
                            throw new InvalidOperationException(
                                $"The status endpoint route {Pattern.RawText} has a '{parameter.Name}' parameter with no value in this request");
                        }

                        builder.Append(Uri.EscapeDataString(value));
                        break;
                }
            }
        }

        return builder.Length == 0 ? "/" : builder.ToString();
    }
}

/// <summary>
///     GH-6284. The default status of an actor that does not implement <see cref="IOperationStatus{TResult}" />, from
///     the progress of its long-running step: running until the step completes, failed when it fails or is cancelled.
///     The latest progress is the result in every state
/// </summary>
public sealed class ActorOperationStatus : IOperationStatus<ActorProgress>
{
    public ActorOperationStatus(ActorProgress? progress)
    {
        Result = progress;
        switch (progress?.Transition)
        {
            case ActorProgressTransition.Completed:
                Status = OperationState.Completed;
                break;

            case ActorProgressTransition.Failed:
                Status = OperationState.Failed;
                Problem = new ProblemDetails
                {
                    Status = StatusCodes.Status500InternalServerError,
                    Title = "The actor's long-running step failed"
                };
                break;

            case ActorProgressTransition.Cancelled:
                Status = OperationState.Failed;
                Problem = new ProblemDetails
                {
                    Status = StatusCodes.Status500InternalServerError,
                    Title = "The actor's long-running step was cancelled"
                };
                break;

            // No step yet, a step under way, or one interrupted by its slot moving, which resumes on the next owner
            default:
                Status = OperationState.Running;
                break;
        }
    }

    public OperationState Status { get; }
    public ActorProgress? Result { get; }
    public ProblemDetails? Problem { get; }
}
