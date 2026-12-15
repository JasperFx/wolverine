#if NET11_0_OR_GREATER
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;

namespace Wolverine.Http.Metadata;

/// <summary>
///     GH-6575. The 202 of an endpoint whose error policies can defer a request to a durable message carries a
///     <c>Location</c> header, so the OpenAPI document says so
/// </summary>
internal sealed class DeferredToMessageLocationTransformer : IOpenApiOperationTransformer
{
    public const string HeaderName = "Location";

    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (operation.Responses is null ||
            !context.Description.ActionDescriptor.EndpointMetadata.OfType<DeferredToMessageMetadata>().Any() ||
            !operation.Responses.TryGetValue(StatusCodes.Status202Accepted.ToString(), out var response) ||
            response is not OpenApiResponse accepted)
        {
            return Task.CompletedTask;
        }

        accepted.Headers ??= new Dictionary<string, IOpenApiHeader>();
        accepted.Headers[HeaderName] = new OpenApiHeader
        {
            Description = "Where to look for the outcome of the request that was deferred to a durable message",
            Required = true,
            Schema = new OpenApiSchema { Type = JsonSchemaType.String }
        };

        return Task.CompletedTask;
    }
}
#endif
