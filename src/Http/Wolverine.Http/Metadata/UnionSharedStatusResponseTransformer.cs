#if NET11_0_OR_GREATER
using Microsoft.AspNetCore.OpenApi;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.OpenApi;
using Wolverine.Http.Resources;
using JsonOptions = Microsoft.AspNetCore.Http.Json.JsonOptions;

namespace Wolverine.Http.Metadata;

/// <summary>
///     GH-6406. A union response may have several cases on one status code, each written as it is. Endpoint metadata
///     lists every case type on that status code, but the ApiExplorer description carries one response type per status
///     code, so the document describes only the first case. This replaces that schema with a <c>oneOf</c> of every case
///     on the status code. For Swashbuckle and NSwag, an application copies the equivalent filter from the guide and sets
///     <see cref="WolverineHttpOptions.UnionOneOfFiltersRegistered" />; otherwise such a union is refused while either one
///     is registered (GH-6413).
/// </summary>
internal sealed class UnionSharedStatusResponseTransformer : IOpenApiOperationTransformer
{
    private readonly OpenApiOptions _options;

    public UnionSharedStatusResponseTransformer(OpenApiOptions options)
    {
        _options = options;
    }

    public async Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (operation.Responses is null ||
            context.Description.ActionDescriptor is not WolverineActionDescriptor { Chain: var chain } ||
            !UnionResponse.TryRead(chain.ResourceType, out var cases))
        {
            return;
        }

        foreach (var shared in UnionResponse.SharedStatusCodes(cases))
        {
            if (!operation.Responses.TryGetValue(shared.Key.ToString(), out var response) || response.Content is null)
            {
                continue;
            }

            foreach (var content in response.Content.Values)
            {
                if (content is not OpenApiMediaType mediaType) continue;

                var choices = new List<IOpenApiSchema>();
                foreach (var @case in shared)
                {
                    choices.Add(await schemaFor(@case.CaseType, context, cancellationToken));
                }

                mediaType.Schema = new OpenApiSchema { OneOf = choices };
            }
        }
    }

    /// <summary>
    ///     A reference to the case type's schema in the document's components, named the way the document names every
    ///     other schema; inline when the application's <see cref="OpenApiOptions.CreateSchemaReferenceId" /> says so
    /// </summary>
    private async Task<IOpenApiSchema> schemaFor(Type caseType, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        var schema = await context.GetOrCreateSchemaAsync(caseType, null, cancellationToken);

        var serializerOptions = context.ApplicationServices.GetService<IOptions<JsonOptions>>()?.Value.SerializerOptions;
        if (serializerOptions == null || context.Document == null) return schema;

        var referenceId = _options.CreateSchemaReferenceId(serializerOptions.GetTypeInfo(caseType));
        if (referenceId == null) return schema;

        // The first case is already described on this status code, and so already in the components
        context.Document.Components ??= new OpenApiComponents();
        context.Document.Components.Schemas ??= new Dictionary<string, IOpenApiSchema>();
        context.Document.Components.Schemas.TryAdd(referenceId, schema);

        return new OpenApiSchemaReference(referenceId, context.Document);
    }
}
#endif
