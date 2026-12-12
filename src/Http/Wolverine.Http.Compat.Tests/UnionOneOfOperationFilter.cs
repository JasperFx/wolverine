#if NET11_0_OR_GREATER
using Microsoft.OpenApi;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace Wolverine.Http.Compat.Tests;

#region sample_swashbuckle_union_one_of_filter
// GH-6413. Describes the union cases that share a status code as oneOf, as
// Wolverine does by itself for Microsoft.AspNetCore.OpenApi. Copy it into your
// application, register it with AddSwaggerGen(), and set
// opts.UnionOneOfFiltersRegistered in MapWolverineEndpoints()
public class UnionOneOfOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        if (operation.Responses is null ||
            context.ApiDescription.ActionDescriptor is not WolverineActionDescriptor action)
        {
            return;
        }

        foreach (var (statusCode, caseTypes) in action.Chain.UnionCasesSharingAStatusCode())
        {
            if (!operation.Responses.TryGetValue(statusCode.ToString(), out var response) ||
                response.Content is null)
            {
                continue;
            }

            var choices = caseTypes
                .Select(type => context.SchemaGenerator.GenerateSchema(type, context.SchemaRepository))
                .ToList();

            foreach (var content in response.Content.Values)
            {
                if (content is OpenApiMediaType mediaType)
                {
                    mediaType.Schema = new OpenApiSchema { OneOf = choices };
                }
            }
        }
    }
}
#endregion
#endif
