#if NET11_0_OR_GREATER
using Microsoft.AspNetCore.OpenApi;
using Microsoft.OpenApi;
using Wolverine.Http.Resources;

namespace Wolverine.Http.Metadata;

/// <summary>
///     GH-6293. A <see cref="StreamResponseAttribute" /> endpoint writes a sequence of items, but its response is
///     described with <c>schema</c>, which says the whole body is one item. OpenAPI 3.2 added <c>itemSchema</c> to the
///     media type for sequential media types, so in a 3.2 document this moves the item's schema there:
///     <list type="bullet">
///         <item><c>application/x-ndjson</c>: the item itself, one per line</item>
///         <item>
///             <c>text/event-stream</c>: one event, with the item as its <c>data</c>, the same shape ASP.NET Core 11
///             gives <c>TypedResults.ServerSentEvents()</c>
///         </item>
///     </list>
///     A JSON array stream is one <c>application/json</c> array, which <c>schema</c> already describes, and a 3.0 or 3.1
///     document is left as it was: neither has a standard way to describe a sequence.
/// </summary>
internal sealed class StreamedResponseItemSchemaTransformer : IOpenApiOperationTransformer
{
    private readonly OpenApiOptions _options;

    public StreamedResponseItemSchemaTransformer(OpenApiOptions options)
    {
        _options = options;
    }

    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (!SupportsItemSchema(_options.OpenApiVersion) ||
            operation.Responses is null ||
            context.Description.ActionDescriptor is not WolverineActionDescriptor
            {
                Chain.StreamedResponse: { Format: StreamFormat.NdJson or StreamFormat.ServerSentEvents } stream
            })
        {
            return Task.CompletedTask;
        }

        foreach (var response in operation.Responses.Values)
        {
            if (response.Content is null ||
                !response.Content.TryGetValue(stream.ContentType, out var content) ||
                content is not OpenApiMediaType { Schema: { } schema, ItemSchema: null } mediaType)
            {
                continue;
            }

            mediaType.ItemSchema = stream.Format == StreamFormat.ServerSentEvents ? eventSchema(schema) : schema;
            mediaType.Schema = null;
        }

        return Task.CompletedTask;
    }

    internal static bool SupportsItemSchema(OpenApiSpecVersion version)
    {
        return version is not (OpenApiSpecVersion.OpenApi2_0 or OpenApiSpecVersion.OpenApi3_0
            or OpenApiSpecVersion.OpenApi3_1);
    }

    private static OpenApiSchema eventSchema(IOpenApiSchema data)
    {
        return new OpenApiSchema
        {
            Type = JsonSchemaType.Object,
            Required = new HashSet<string> { "data" },
            Properties = new Dictionary<string, IOpenApiSchema>
            {
                ["data"] = data,
                ["event"] = new OpenApiSchema { Type = JsonSchemaType.String },
                ["id"] = new OpenApiSchema { Type = JsonSchemaType.String }
            }
        };
    }
}
#endif
