using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http;

/// <summary>
///     GH-6275. What an HTTP endpoint writes for a missing resource answered with a 404: a null response body, a
///     <c>[Required]</c> parameter that is null, or an <c>[Entity]</c>, aggregate or document load that found nothing
///     under the default <c>OnMissing.Simple404</c>.
/// </summary>
public enum MissingResourceBody
{
    /// <summary>
    ///     The default, and what every earlier version wrote: an empty 404.
    /// </summary>
    Empty,

    /// <summary>
    ///     A 404 with a <see cref="Microsoft.AspNetCore.Mvc.ProblemDetails" /> body (<c>application/problem+json</c>),
    ///     shaped by <see cref="WolverineHttpOptions.CustomizeMissingResourceProblem" /> when that is set.
    /// </summary>
    ProblemDetails
}

/// <summary>
///     GH-6275. A missing resource about to be answered with a <see cref="ProblemDetails" /> body. Handed to
///     <see cref="WolverineHttpOptions.CustomizeMissingResourceProblem" /> so the application can shape the
///     problem's title, detail, type or extensions before it is written.
/// </summary>
public sealed class MissingResource
{
    internal MissingResource(HttpContext httpContext, Type resourceType, object? identity, ProblemDetails problem)
    {
        HttpContext = httpContext;
        ResourceType = resourceType;
        Identity = identity;
        Problem = problem;
    }

    /// <summary>
    ///     The current request.
    /// </summary>
    public HttpContext HttpContext { get; }

    /// <summary>
    ///     The type of the resource that was not found: the loaded entity, aggregate or document, the
    ///     <c>[Required]</c> parameter's type, or the endpoint's response type.
    /// </summary>
    public Type ResourceType { get; }

    /// <summary>
    ///     The identity the resource was looked up by, when it was loaded by a single identity value. Null for a
    ///     null response body or a <c>[Required]</c> parameter.
    /// </summary>
    public object? Identity { get; }

    /// <summary>
    ///     The problem that will be written. Its <see cref="ProblemDetails.Status" /> is the status code of the
    ///     response; change the other members freely.
    /// </summary>
    public ProblemDetails Problem { get; }
}
