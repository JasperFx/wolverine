using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.JsonPatch.SystemTextJson;
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http.JsonPatch;

public static class JsonPatchExtensions
{
    /// <summary>
    ///     GH-6277. Accept JSON Patch (RFC 6902) request bodies: every endpoint whose request body is a
    ///     <see cref="JsonPatchDocument{TModel}" /> accepts <c>application/json-patch+json</c> (and
    ///     <c>application/json</c>), and documents that in OpenAPI
    /// </summary>
    public static WolverineHttpOptions UseJsonPatch(this WolverineHttpOptions options)
    {
        if (!options.Policies.OfType<JsonPatchPolicy>().Any())
        {
            options.AddPolicy<JsonPatchPolicy>();
        }

        return options;
    }

    /// <summary>
    ///     GH-6277. Apply the patch to <paramref name="target" /> in place, and say what went wrong as a 422
    ///     <see cref="ProblemDetails" />. Returns <see cref="WolverineContinue.NoProblems" /> on success, so it can be the
    ///     return value of a <c>Validate</c> or <c>Before</c> method.
    /// </summary>
    public static ProblemDetails ApplyToOrProblem<T>(this JsonPatchDocument<T> patch, T target) where T : class
    {
        var errors = new List<string>();

        try
        {
            patch.ApplyTo(target, error => errors.Add(error.ErrorMessage));
        }
        catch (Exception e) when (e is Microsoft.AspNetCore.JsonPatch.SystemTextJson.Exceptions.JsonPatchException
                                      or InvalidOperationException or FormatException)
        {
            errors.Add(e.Message);
        }

        if (errors.Count == 0) return WolverineContinue.NoProblems;

        var problem = new ProblemDetails
        {
            Status = StatusCodes.Status422UnprocessableEntity,
            Title = "The JSON patch could not be applied",
            Detail = string.Join("; ", errors)
        };

        problem.Extensions["errors"] = errors;
        return problem;
    }
}

/// <summary>
///     GH-6277. Replaces the plain <c>application/json</c> Accepts metadata of an endpoint whose request body is a
///     <see cref="JsonPatchDocument{TModel}" /> with <c>application/json-patch+json</c> and <c>application/json</c>, so
///     the route matcher lets a JSON Patch request through and OpenAPI describes it
/// </summary>
internal class JsonPatchPolicy : IHttpPolicy
{
    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains)
        {
            if (!IsJsonPatch(chain.RequestType)) continue;

            var requestType = chain.RequestType!;
            chain.Metadata.Add(builder =>
            {
                for (var i = builder.Metadata.Count - 1; i >= 0; i--)
                {
                    if (builder.Metadata[i] is IAcceptsMetadata accepts && accepts.RequestType == requestType)
                    {
                        builder.Metadata.RemoveAt(i);
                    }
                }
            });

            chain.Metadata.Accepts(requestType, false, "application/json-patch+json", "application/json");
        }
    }

    internal static bool IsJsonPatch(Type? type)
        => type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(JsonPatchDocument<>);
}
