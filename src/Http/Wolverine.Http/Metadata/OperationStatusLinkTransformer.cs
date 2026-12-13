#if NET11_0_OR_GREATER
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.OpenApi;
using Microsoft.AspNetCore.Routing;
using Microsoft.OpenApi;

namespace Wolverine.Http.Metadata;

/// <summary>
///     GH-6284. Links the 202 response of an endpoint that returns <see cref="AcceptedOperation{TOperation}" /> to the
///     operation of its generated status endpoint, as an OpenAPI link named <c>status</c>: the <c>id</c> comes from
///     the <c>id</c> of the 202 body, and any other route parameter from the starting request's path
/// </summary>
internal sealed partial class OperationStatusLinkTransformer : IOpenApiOperationTransformer
{
    public const string LinkName = "status";

    public Task TransformAsync(OpenApiOperation operation, OpenApiOperationTransformerContext context,
        CancellationToken cancellationToken)
    {
        if (operation.Responses is null ||
            context.Description.ActionDescriptor is not WolverineActionDescriptor { Chain.OperationStatusChain: { } status } ||
            !operation.Responses.TryGetValue(StatusCodes.Status202Accepted.ToString(), out var response) ||
            response is not OpenApiResponse accepted)
        {
            return Task.CompletedTask;
        }

        var link = new OpenApiLink
        {
            Description = "Poll the status of the accepted operation",
            Parameters = new Dictionary<string, RuntimeExpressionAnyWrapper>()
        };

        var operationId = status.OpenApiOperationId ??
                          status.Endpoint?.Metadata.GetOrderedMetadata<IEndpointNameMetadata>().LastOrDefault()?.EndpointName;
        if (operationId != null)
        {
            link.OperationId = operationId;
        }
        else
        {
            var path = constraints().Replace(status.RoutePattern!.RawText!, "{$1}");
            link.OperationRef = $"#/paths/{path.Replace("~", "~0").Replace("/", "~1")}/get";
        }

        foreach (var parameter in status.RoutePattern!.Parameters)
        {
            var expression = parameter.Name == OperationStatusLink.IdParameter
                ? "$response.body#/id"
                : $"$request.path.{parameter.Name}";

            link.Parameters[parameter.Name] = new RuntimeExpressionAnyWrapper
            {
                Expression = RuntimeExpression.Build(expression)
            };
        }

        accepted.Links ??= new Dictionary<string, IOpenApiLink>();
        accepted.Links[LinkName] = link;

        return Task.CompletedTask;
    }

    // {id:guid} -> {id}, as the document writes its paths
    [GeneratedRegex("\\{([^:}?*=]+)[^}]*\\}")]
    private static partial Regex constraints();
}
#endif
