using System.Text.Json;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Configuration;
using Wolverine.Http.CodeGen;
using Wolverine.Http.Resources;
using Wolverine.Middleware;
using Wolverine.Runtime.Serialization;

namespace Wolverine.Http;

public partial class HttpGraph
{
    private const string HttpJsonOptions = "The HTTP JSON options (ConfigureHttpJsonOptions)";

    /// <summary>
    ///     GH-6566. Every type the endpoints read or write with System.Text.Json, for the startup check of
    ///     <see cref="WolverineOptions.AssertAllJsonTypeInfoExists" />: each JSON request body, each resource written as
    ///     JSON (<see cref="CreationResponse{T}" /> and <see cref="AcceptResponse" /> included), and the ProblemDetails
    ///     shapes Wolverine.Http writes for them -- the <c>long</c> line number and byte position of a malformed body's
    ///     400, and the <c>string[]</c> of a <c>Validate</c> method's messages.
    /// </summary>
    /// <remarks>
    ///     Read from the chain model and the endpoint classes' own <c>Validate</c>, <c>Before</c> and <c>Load</c>
    ///     methods, not from generated code: in <see cref="JasperFx.CodeGeneration.TypeLoadMode.Static" /> the frames are
    ///     never built. Middleware applied from other types, and custom resource writer policies, are not seen. Asked of
    ///     the resolver chain the endpoints read and write with, so a context Wolverine.Http adds to that chain itself is
    ///     counted like any of the application's own.
    /// </remarks>
    internal void AddJsonTypeInfoRequirements(JsonTypeInfoAssertion assertion, JsonSerializerOptions options)
    {
        // Newtonsoft reads and writes these endpoints, not System.Text.Json
        if (NewtonsoftCodeGen != null) return;

        foreach (var chain in _chains)
        {
            var route = $"{chain.HttpMethods.Join("/")} {chain.RoutePattern?.RawText}";

            if (readsJsonBody(chain))
            {
                assertion.Require(options, HttpJsonOptions, chain.RequestType!, $"the request body of {route}");
                assertion.Require(options, HttpJsonOptions, typeof(ProblemDetails),
                    $"the 400 ProblemDetails of a malformed request body at {route}");
                assertion.Require(options, HttpJsonOptions, typeof(long),
                    $"the line number and byte position in the 400 ProblemDetails of a malformed request body at {route}");
            }

            foreach (var resource in jsonResourceTypes(chain))
            {
                assertion.Require(options, HttpJsonOptions, resource, $"the response body of {route}");
            }

            foreach (var (type, usage) in problemShapesOfBeforeMethods(chain))
            {
                assertion.Require(options, HttpJsonOptions, type, $"{usage} of {route}");
            }
        }
    }

    private static bool readsJsonBody(HttpChain chain)
    {
        if (!chain.HasRequestType || !chain.ReadsRequestBody || chain.IsFormData || chain.StreamsMultipartBody)
        {
            return false;
        }

        return !RawBodyStrategy.SupportedTypes.Contains(chain.RequestType!);
    }

    private static IEnumerable<Type> jsonResourceTypes(HttpChain chain)
    {
        if (!chain.HasResourceType() || chain.StreamedResponse != null) yield break;

        var resource = chain.ResourceType!;

        if (UnionResponse.TryRead(resource, chain.UnionSharedStatusCodesRefusedBy, out var cases))
        {
            foreach (var @case in cases.Where(x => x.Kind is UnionCaseKind.Json or UnionCaseKind.HttpAware))
            {
                yield return @case.CaseType;
            }

            yield break;
        }

        if (resource.CanBeCastTo<IResult>() || resource == typeof(string) || resource == typeof(int)) yield break;

        // GH-6281: a paged list is written by its own writer
        if (chain.TryFindPagedListElementType(out _)) yield break;

        yield return resource;
    }

    private static IEnumerable<(Type Type, string Usage)> problemShapesOfBeforeMethods(HttpChain chain)
    {
        // GH-6773: an endpoint named like a Before method is not one, as MiddlewarePolicy.FilterMethods decides
        IHasEntryPointMethods entryPoints = chain;
        var methods = chain.Method.HandlerType.GetMethods()
            .Where(x => MiddlewarePolicy.BeforeMethodNames.Contains(x.Name) && !entryPoints.IsEntryPoint(x));

        foreach (var method in methods)
        {
            foreach (var returned in returnedTypes(method.ReturnType))
            {
                if (returned.CanBeCastTo<ProblemDetails>())
                {
                    yield return (typeof(ProblemDetails), $"the ProblemDetails {method.Name}() returns");
                }
                else if (method.Name is "Validate" or "ValidateAsync" &&
                         SimpleValidationContinuationPolicy.IsValidationResult(returned))
                {
                    if (returned == typeof(ValidationOutcome))
                    {
                        yield return (typeof(ValidationProblemDetails),
                            $"the ValidationProblemDetails written for the messages {method.Name}() returns");
                        yield return (typeof(Dictionary<string, string[]>),
                            $"the errors in the ValidationProblemDetails written for the messages {method.Name}() returns");
                    }
                    else
                    {
                        yield return (typeof(ProblemDetails),
                            $"the 400 ProblemDetails written for the messages {method.Name}() returns");
                        yield return (typeof(string[]),
                            $"the errors in the 400 ProblemDetails written for the messages {method.Name}() returns");
                    }
                }
            }
        }
    }

    private static IEnumerable<Type> returnedTypes(Type returnType)
    {
        if (returnType.IsGenericType &&
            (returnType.GetGenericTypeDefinition() == typeof(Task<>) ||
             returnType.GetGenericTypeDefinition() == typeof(ValueTask<>)))
        {
            returnType = returnType.GetGenericArguments()[0];
        }

        if (returnType.IsGenericType && returnType.FullName!.StartsWith("System.ValueTuple`"))
        {
            return returnType.GetGenericArguments();
        }

        return [returnType];
    }
}
