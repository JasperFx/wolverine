using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Wolverine.Middleware;

namespace Wolverine.Http;

public partial class HttpChain
{
    /// <summary>
    ///     GH-6551. The status a <see cref="ProblemDetails" /> returned from an <c>OnCommitFailed</c> method is described
    ///     with in OpenAPI, unless the method says otherwise with <c>[ProducesResponseType]</c>: a failed commit is most
    ///     often a lost race
    /// </summary>
    public const int DefaultCommitFailureStatusCode = StatusCodes.Status409Conflict;

    private readonly List<Type> _commitFailureResultTypes = [];

    /// <summary>
    ///     GH-6551. An endpoint's own <c>OnCommitFailed</c> methods need a commit to catch a failure of. Once the policies
    ///     have run, an endpoint that commits nothing is a startup error. Then the responses the methods can answer with
    ///     go into the endpoint's OpenAPI description.
    /// </summary>
    internal void ResolveCommitFailures()
    {
        if (CommitFailureHandlers.Count == 0) return;

        if (!IsTransactional)
        {
            var own = CommitFailureHandlers.Where(x => !x.FromMiddleware).ToArray();
            if (own.Length > 0)
            {
                // GH-6571. AutoApplyTransactions() leaves a GET or QUERY that changes nothing out of the transaction
                var why = IsSideEffectFreeRead()
                    ? " It is a GET or QUERY endpoint that changes nothing, which AutoApplyTransactions() leaves out of the transaction, so there is no commit to fail. Remove the OnCommitFailed methods, or mark the endpoint [Transactional] if it really does write."
                    : " Apply transactions to it, for example with opts.Policies.AutoApplyTransactions() or [Transactional].";

                throw new InvalidWolverineMiddlewareException(
                    $"HTTP endpoint {describeForErrors()} has OnCommitFailed methods ({own.Select(x => x.ToString()).Join(", ")}), but it does not commit a transaction for them to catch a failure of.{why} An OnCommitFailed method on an endpoint class applies to every endpoint in that class, so give an endpoint with OnCommitFailed a class of its own.");
            }

            // A middleware type's methods only apply where there is a commit
            return;
        }

        foreach (var handler in CommitFailureHandlers)
        {
            var declared = handler.Method.GetCustomAttributes(true)
                .Where(x => x is IProducesResponseTypeMetadata or Microsoft.AspNetCore.Mvc.ApiExplorer.IApiResponseMetadataProvider)
                .ToArray();
            foreach (var metadata in declared) Metadata.WithMetadata(metadata);
            if (declared.Length > 0) continue;

            var returnType = handler.Method.ReturnType;
            if (returnType.IsGenericType && (returnType.GetGenericTypeDefinition() == typeof(Task<>) ||
                                             returnType.GetGenericTypeDefinition() == typeof(ValueTask<>)))
            {
                returnType = returnType.GetGenericArguments()[0];
            }

            if (returnType.CanBeCastTo<ProblemDetails>())
            {
                Metadata.Produces<ProblemDetails>(DefaultCommitFailureStatusCode, "application/problem+json");
            }
            else if (returnType.CanBeCastTo(typeof(IEndpointMetadataProvider)))
            {
                _commitFailureResultTypes.Add(returnType);
            }
        }
    }

    private void describeCommitFailureResults(RouteEndpointBuilder builder)
    {
        foreach (var type in _commitFailureResultTypes) tryApplyAsEndpointMetadataProvider(type, builder);
    }
}
