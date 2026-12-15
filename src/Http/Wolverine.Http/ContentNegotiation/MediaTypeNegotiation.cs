using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;

namespace Wolverine.Http.ContentNegotiation;

/// <summary>
///     GH-6278. Opt one endpoint, or every endpoint in a class, into RFC 9110 content negotiation, as
///     <see cref="WolverineHttpOptions.NegotiateMediaTypes" /> does for the whole application:
///     <list type="bullet">
///         <item>
///             The <c>Accept</c> header picks among the endpoint's <see cref="WritesAttribute" /> writers (and the JSON
///             fallback in <see cref="ConnegMode.Loose" />) by quality, honouring wildcards (<c>*/*</c>,
///             <c>text/*</c>), structured suffixes (<c>application/*+json</c>) and <c>q=0</c>, and a request nothing
///             matches is a 406.
///         </item>
///         <item>
///             The request's <c>Content-Type</c> picks among the endpoint's <see cref="ReadsAttribute" /> readers and
///             JSON, and a <c>Content-Type</c> none of them reads is a 415.
///         </item>
///     </list>
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class NegotiateMediaTypesAttribute : Attribute;

/// <summary>
///     GH-6278. A static <see cref="ReadsAttribute" /> method on an endpoint class that reads the request body for one
///     content type
/// </summary>
internal sealed class ContentTypeReader
{
    private ContentTypeReader(string contentType, Type handlerType, MethodInfo method, bool isAsync)
    {
        ContentType = contentType;
        HandlerType = handlerType;
        Method = method;
        IsAsync = isAsync;
    }

    public string ContentType { get; }
    public Type HandlerType { get; }
    public MethodInfo Method { get; }
    public bool IsAsync { get; }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Endpoint types are rooted by endpoint discovery; this is the dynamic codegen path. AOT consumers pre-generate via TypeLoadMode.Static.")]
    internal static List<ContentTypeReader> Discover(Type handlerType, Type requestType)
    {
        var readers = new List<ContentTypeReader>();

        foreach (var method in handlerType.GetMethods(BindingFlags.Public | BindingFlags.Static))
        {
            if (!method.TryGetAttribute<ReadsAttribute>(out var att)) continue;

            var parameters = method.GetParameters();
            if (parameters.Length != 1 || parameters[0].ParameterType != typeof(HttpContext))
            {
                throw new InvalidHttpBindingException(
                    $"[Reads(\"{att.ContentType}\")] method {handlerType.FullNameInCode()}.{method.Name} must take a single HttpContext argument");
            }

            var returned = method.ReturnType;
            var isAsync = false;
            if (returned.IsGenericType &&
                (returned.GetGenericTypeDefinition() == typeof(Task<>) || returned.GetGenericTypeDefinition() == typeof(ValueTask<>)))
            {
                returned = returned.GetGenericArguments()[0];
                isAsync = true;
            }

            if (!returned.CanBeCastTo(requestType))
            {
                throw new InvalidHttpBindingException(
                    $"[Reads(\"{att.ContentType}\")] method {handlerType.FullNameInCode()}.{method.Name} returns " +
                    $"{method.ReturnType.FullNameInCode()}, but the request body is {requestType.FullNameInCode()}");
            }

            readers.Add(new ContentTypeReader(att.ContentType, handlerType, method, isAsync));
        }

        return readers;
    }
}
