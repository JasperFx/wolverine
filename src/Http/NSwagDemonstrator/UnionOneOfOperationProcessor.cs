using Namotion.Reflection;
using NJsonSchema;
using NSwag.Generation.AspNetCore;
using NSwag.Generation.Processors;
using NSwag.Generation.Processors.Contexts;
using Wolverine.Http;

namespace NSwagDemonstrator;

#region sample_nswag_union_one_of_processor
// GH-6413. Describes the union cases that share a status code as oneOf, as
// Wolverine does by itself for Microsoft.AspNetCore.OpenApi. Copy it into your
// application, add it to the document's OperationProcessors, and set
// opts.UnionOneOfFiltersRegistered in MapWolverineEndpoints()
public class UnionOneOfOperationProcessor : IOperationProcessor
{
    public bool Process(OperationProcessorContext context)
    {
        if (context is not AspNetCoreOperationProcessorContext aspNetCore ||
            aspNetCore.ApiDescription.ActionDescriptor is not WolverineActionDescriptor action)
        {
            return true;
        }

        var responses = context.OperationDescription.Operation.Responses;
        foreach (var (statusCode, caseTypes) in action.Chain.UnionCasesSharingAStatusCode())
        {
            if (!responses.TryGetValue(statusCode.ToString(), out var response)) continue;

            var oneOf = new JsonSchema();
            foreach (var caseType in caseTypes)
            {
                oneOf.OneOf.Add(context.SchemaGenerator.GenerateWithReferenceAndNullability<JsonSchema>(
                    caseType.ToContextualType(), false, context.SchemaResolver));
            }

            foreach (var content in response.Content.Values)
            {
                content.Schema = oneOf;
            }
        }

        return true;
    }
}
#endregion
