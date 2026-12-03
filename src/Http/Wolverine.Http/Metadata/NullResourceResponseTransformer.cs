#if NET11_0_OR_GREATER
using System.Reflection;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Wolverine.Http.Metadata;

/// <summary>
///     GH-6113. Microsoft.AspNetCore.OpenApi 11 (dotnet/aspnetcore#63325) reads the nullability of an endpoint's
///     return value off its <see cref="MethodInfo" /> and, when the return is nullable, wraps the schema of
///     <b>every</b> response of the operation in <c>oneOf: [{ type: null }, T]</c> -- the 200 body and the 400
///     <c>ProblemDetails</c> alike. That fits a minimal API, which serializes a null return as a <c>null</c> 200
///     body. It does not fit Wolverine, where a null resource is answered with an empty 404 (or an opted-in 204)
///     and a <c>null</c> is never written into any body. This transformer removes the <c>null</c> branch again for
///     Wolverine endpoints whose resource return is nullable, so generated clients do not type those responses as
///     <c>T | null</c>.
/// </summary>
internal sealed class NullResourceResponseTransformer : IOpenApiOperationTransformer
{
    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (operation.Responses is null ||
            context.Description.ActionDescriptor is not WolverineActionDescriptor { Chain: var chain } ||
            !ReturnsNullableResource(chain))
        {
            return Task.CompletedTask;
        }

        foreach (var response in operation.Responses.Values)
        {
            if (response.Content is null)
            {
                continue;
            }

            foreach (var content in response.Content.Values)
            {
                if (content is OpenApiMediaType mediaType && TryUnwrapNullable(mediaType.Schema, out var schema))
                {
                    mediaType.Schema = schema;
                }
            }
        }

        return Task.CompletedTask;
    }

    /// <summary>
    ///     The same test ASP.NET Core applies (<c>TypeExtensions.ShouldApplyNullableResponseSchema</c>): is the
    ///     endpoint method's return, inside any <c>Task&lt;T&gt;</c> or <c>ValueTask&lt;T&gt;</c>, nullable?
    /// </summary>
    internal static bool ReturnsNullableResource(HttpChain chain)
    {
        if (!chain.HasResourceType())
        {
            return false;
        }

        if (Nullable.GetUnderlyingType(chain.ResourceType!) != null)
        {
            return true;
        }

        var method = chain.Method.Method;
        var nullability = new NullabilityInfoContext().Create(method.ReturnParameter);
        var returnType = method.ReturnType;
        if (returnType.IsGenericType &&
            (returnType.GetGenericTypeDefinition() == typeof(Task<>) ||
             returnType.GetGenericTypeDefinition() == typeof(ValueTask<>)))
        {
            nullability = nullability.GenericTypeArguments[0];
        }

        return nullability.WriteState == NullabilityState.Nullable;
    }

    /// <summary>
    ///     Matches only the wrapper ASP.NET Core builds (<c>CreateOneOfNullableWrapper</c>): a schema with nothing
    ///     but a two member <c>oneOf</c>, one of them a bare <c>{ type: null }</c>.
    /// </summary>
    internal static bool TryUnwrapNullable(IOpenApiSchema? candidate, out IOpenApiSchema schema)
    {
        schema = null!;

        if (candidate is not OpenApiSchema { Type: null, OneOf: { Count: 2 } members } wrapper ||
            wrapper.AnyOf is { Count: > 0 } || wrapper.AllOf is { Count: > 0 } ||
            wrapper.Properties is { Count: > 0 })
        {
            return false;
        }

        var nulls = members.Where(isNullSchema).ToArray();
        var others = members.Where(x => !isNullSchema(x)).ToArray();
        if (nulls.Length != 1 || others.Length != 1)
        {
            return false;
        }

        schema = others[0];
        return true;
    }

    private static bool isNullSchema(IOpenApiSchema schema)
    {
        return schema is OpenApiSchema { Type: JsonSchemaType.Null, OneOf: null or { Count: 0 } };
    }
}
#endif
