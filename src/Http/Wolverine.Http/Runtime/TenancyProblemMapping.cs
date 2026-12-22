using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using JasperFx.MultiTenancy;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http.Runtime;

/// <summary>
/// GH-4516. Maps an <b>unknown</b> tenant id onto a 404 ProblemDetails instead of letting it escape as a 500.
///
/// <para>
/// A <b>missing</b> mandatory tenant id is already handled: <c>[RequiresTenant]</c> stops the request with a
/// 400 ProblemDetails through <c>HttpHandler.WriteTenantIdNotFound</c>. But a tenant id that is present on
/// the request and simply has no database or registration behind it throws
/// <see cref="UnknownTenantIdException"/> from the store or from Wolverine's own tenant sources, which
/// Wolverine.Http did not catch -- so the client got a 500 for what is a client-side error.
/// </para>
///
/// <para>
/// 404 rather than 400 on purpose: it reads as "the thing you addressed does not exist", and it keeps 400
/// meaning "you did not say which tenant", which is the distinction the two failures actually have.
/// </para>
/// </summary>
public static class UnknownTenantMiddleware
{
    public static ProblemDetails OnException(UnknownTenantIdException ex)
    {
        return TenancyProblemMapping.ToUnknownTenantProblemDetails(ex);
    }
}

/// <summary>
/// GH-4516. The one place the tenancy ProblemDetails are shaped, so they cannot drift from each other or
/// from <see cref="ConflictMapping"/>.
/// </summary>
public static class TenancyProblemMapping
{
    public const int UnknownTenantStatusCode = StatusCodes.Status404NotFound;

    public static ProblemDetails ToUnknownTenantProblemDetails(Exception ex)
    {
        return new ProblemDetails
        {
            Status = UnknownTenantStatusCode,
            // GH-4586: DisabledTenantException subclasses UnknownTenantIdException, so it arrives here
            // too. The status code is deliberately the same -- from outside, a tenant that was switched
            // off is not addressable -- but titling it "Unknown tenant" would tell an operator the
            // opposite of what happened.
            Title = ex is DisabledTenantException ? "Disabled tenant" : "Unknown tenant",
            // GH-6202: the message without the error reference line its exception ends with
            Detail = WolverineErrorReference.MessageForClients(ex)
        };
    }

    /// <summary>
    /// The default set of chains this mapping applies to: the ones that can actually resolve a tenant, and
    /// so are the only ones that can fail to. A chain that is explicitly
    /// <see cref="Wolverine.Http.TenancyMode.None"/> -- or that never declared a tenancy mode at all --
    /// has nothing to report.
    /// </summary>
    public static bool IsTenanted(HttpChain chain)
    {
        return chain.TenancyMode is TenancyMode.Required or TenancyMode.Maybe;
    }

    /// <summary>
    /// GH-6874. The default set of chains: <see cref="IsTenanted(HttpChain)"/>, and also a chain
    /// with no tenancy mode of its own in an application that detects a tenant id for every endpoint
    /// (<c>opts.TenantId.IsRouteArgumentNamed(...)</c> and the like). Such a chain gets the tenant detection
    /// frame, so it resolves a tenant and can fail to.
    /// </summary>
    internal static bool IsTenanted(HttpChain chain, WolverineHttpOptions options)
    {
        return IsTenanted(chain) || (chain.TenancyMode == null && options.TenantIdDetection.Strategies.Count > 0);
    }

    /// <summary>
    /// GH-6874. The generated code's catch block for <see cref="UnknownTenantMiddleware"/> only covers what
    /// runs inside its try block, and a Marten, Polecat or Fisher session is opened before that. With a
    /// database per tenant, opening the session is exactly where an unknown tenant id is found out. So the
    /// mapped chains also answer from around the generated handler, as <see cref="ConflictMapping"/> does for
    /// a concurrency failure: only before the response has started, and leaving the failure to the
    /// endpoint's error policies first.
    /// </summary>
    internal static RequestDelegate AnswerUnknownTenants(RequestDelegate inner) =>
        async context =>
        {
            try
            {
                await inner(context).ConfigureAwait(false);
            }
            catch (UnknownTenantIdException e) when (!context.Response.HasStarted &&
                                                     HttpErrorPolicyExecution.ShouldHandleInEndpoint(e))
            {
                var problem = ToUnknownTenantProblemDetails(e);
                problem.Instance ??= context.Request.Path;
                await Results.Problem(problem).ExecuteAsync(context).ConfigureAwait(false);
            }
        };
}

/// <summary>
/// GH-4516. Stamps <c>ProducesProblem(404)</c> on the tenanted chains, so the OpenAPI document advertises
/// the unknown-tenant response the same way <see cref="ConflictProblemPolicy"/> advertises the conflict.
/// </summary>
public class UnknownTenantProblemPolicy : IHttpPolicy
{
    private readonly Func<HttpChain, bool> _filter;

    public UnknownTenantProblemPolicy(Func<HttpChain, bool> filter)
    {
        _filter = filter;
    }

    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains.Where(_filter))
        {
            chain.Metadata.ProducesProblem(TenancyProblemMapping.UnknownTenantStatusCode);

            // GH-6874: and answers an unknown tenant thrown before the generated try block
            chain.AnswersUnknownTenant = true;
        }
    }
}
