using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using JasperFx.Events;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine.Middleware;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;

namespace Wolverine.Http.Runtime;

/// <summary>
/// GH-4512. Maps the Critter Stack's commit-time concurrency failures onto a 409 ProblemDetails response
/// instead of letting them escape as an unhandled 500.
///
/// <para>
/// GH-5459: this is the one conflict mapping for Marten, Polecat and Fisher alike, because all three throw the
/// shared JasperFx.Events exception types (or subclasses of them):
/// </para>
/// <list type="bullet">
/// <item>Everything deriving from <see cref="ConcurrencyException"/> -- <c>EventStreamUnexpectedMaxEventIdException</c>
/// from the event store, document revision/version violations, <c>DcbConcurrencyException</c> and
/// <c>SagaConcurrencyException</c>.</item>
/// <item><see cref="StreamLockedException"/>, what <c>FetchForExclusiveWriting</c> throws on a contended stream.
/// As of JasperFx 3.0 it derives from <see cref="ConcurrencyException"/> too; it keeps its own handler so the
/// lock timeout stays mapped explicitly.</item>
/// <item><see cref="ExistingStreamIdCollisionException"/>, what <c>StartStream</c> throws when the stream id is
/// already taken. It is not a <see cref="ConcurrencyException"/>, but it is the same kind of failure from the
/// client's side: the request conflicts with the current state of the resource.</item>
/// <item><see cref="DuplicateNaturalKeyException"/>, what a commit throws when a second stream claims a natural key
/// another stream already has. Not a <see cref="ConcurrencyException"/> either, and a conflict for the same
/// reason.</item>
/// </list>
/// </summary>
public static class ConcurrencyExceptionMiddleware
{
    public static ProblemDetails OnException(ConcurrencyException ex, WolverineHttpOptions options)
    {
        return ConflictMapping.ToProblemDetails(ex, options);
    }

    /// <summary>
    /// GH-5142. The store-agnostic exclusive-lock failure. A lost race for the stream lock, so a 409 the
    /// client can retry, exactly like an optimistic concurrency failure. A <see cref="ConcurrencyException"/>
    /// since JasperFx 3.0; generated catch blocks are ordered most-specific first, so the two never collide.
    /// </summary>
    public static ProblemDetails OnException(StreamLockedException ex, WolverineHttpOptions options)
    {
        return ConflictMapping.ToProblemDetails(ex, options);
    }

    /// <summary>
    /// GH-5459. <c>StartStream</c> with an id that already exists, on any of Marten, Polecat or Fisher. The
    /// stream the client asked to create is already there, so a 409 rather than a 500.
    /// </summary>
    public static ProblemDetails OnException(ExistingStreamIdCollisionException ex, WolverineHttpOptions options)
    {
        return ConflictMapping.ToProblemDetails(ex, options);
    }

    /// <summary>
    /// A second stream claiming a natural key that another stream already has, on any store. The key the client
    /// asked for is taken, so a 409 rather than a 500.
    /// </summary>
    public static ProblemDetails OnException(DuplicateNaturalKeyException ex, WolverineHttpOptions options)
    {
        return ConflictMapping.ToProblemDetails(ex, options);
    }

    /// <summary>
    /// A commit that fails several version checks at once (Marten's <c>SaveChangesAsync</c> with two
    /// <c>[UseOptimisticConcurrency]</c> documents, say) throws an <see cref="AggregateException"/> carrying one
    /// <see cref="ConcurrencyException"/> per failed check. Still a lost race, still the client's to retry.
    /// </summary>
    public static ProblemDetails OnException(AggregateException ex, WolverineHttpOptions options)
    {
        return ConflictMapping.ToProblemDetails(ex, options);
    }

    /// <summary>
    /// Becomes <c>catch (AggregateException ex) when (...)</c>, so an aggregate with anything other than
    /// concurrency failures in it is not swallowed here but falls through to the sibling catch clauses.
    /// </summary>
    public static bool OnExceptionFilter(AggregateException ex)
    {
        return ConflictMapping.IsConflict(ex);
    }
}

/// <summary>
/// GH-6575. <see cref="ConcurrencyExceptionMiddleware" /> for an endpoint with error policies: every conflict is
/// caught only when the error policies have nothing to do about it. An exception a policy will retry, defer to a
/// message, answer differently or let propagate escapes the endpoint to the policies instead, and the 409 is the
/// answer once they are done with it. The same methods otherwise, so an endpoint without error policies keeps the
/// plain middleware and the code generated for it does not change.
/// </summary>
public static class ConcurrencyExceptionMiddlewareYieldingToErrorPolicies
{
    public static ProblemDetails OnException(ConcurrencyException ex, WolverineHttpOptions options)
        => ConflictMapping.ToProblemDetails(ex, options);

    public static bool OnExceptionFilter(ConcurrencyException ex) => HttpErrorPolicyExecution.ShouldHandleInEndpoint(ex);

    public static ProblemDetails OnException(StreamLockedException ex, WolverineHttpOptions options)
        => ConflictMapping.ToProblemDetails(ex, options);

    public static bool OnExceptionFilter(StreamLockedException ex) => HttpErrorPolicyExecution.ShouldHandleInEndpoint(ex);

    public static ProblemDetails OnException(ExistingStreamIdCollisionException ex, WolverineHttpOptions options)
        => ConflictMapping.ToProblemDetails(ex, options);

    public static bool OnExceptionFilter(ExistingStreamIdCollisionException ex) =>
        HttpErrorPolicyExecution.ShouldHandleInEndpoint(ex);

    public static ProblemDetails OnException(DuplicateNaturalKeyException ex, WolverineHttpOptions options)
        => ConflictMapping.ToProblemDetails(ex, options);

    public static bool OnExceptionFilter(DuplicateNaturalKeyException ex) =>
        HttpErrorPolicyExecution.ShouldHandleInEndpoint(ex);

    public static ProblemDetails OnException(AggregateException ex, WolverineHttpOptions options)
        => ConflictMapping.ToProblemDetails(ex, options);

    public static bool OnExceptionFilter(AggregateException ex) =>
        ConflictMapping.IsConflict(ex) && HttpErrorPolicyExecution.ShouldHandleInEndpoint(ex);
}

/// <summary>
/// GH-4512. The one place a conflict ProblemDetails is shaped.
/// </summary>
public static class ConflictMapping
{
    public const int ConflictStatusCode = 409;

    /// <summary>
    /// True when the aggregate is non-empty and every leaf exception, however deeply nested, is one this mapping
    /// answers with a 409 on its own: a <see cref="ConcurrencyException"/>, an
    /// <see cref="ExistingStreamIdCollisionException"/>, a <see cref="DuplicateNaturalKeyException"/> or (GH-6619) EF
    /// Core's <c>DbUpdateConcurrencyException</c>.
    /// </summary>
    public static bool IsConflict(AggregateException ex)
    {
        var inner = ex.Flatten().InnerExceptions;
        return inner.Count > 0 && inner.All(isConflictLeaf);
    }

    /// <summary>
    /// GH-6619. True for every exception this mapping answers with a 409: a <see cref="ConcurrencyException"/>
    /// (<c>DcbConcurrencyException</c>, <c>SagaConcurrencyException</c>, <see cref="StreamLockedException"/> and the
    /// stores' own version violations among them), an <see cref="ExistingStreamIdCollisionException"/>, a
    /// <see cref="DuplicateNaturalKeyException"/>, EF Core's <c>DbUpdateConcurrencyException</c>, and an
    /// <see cref="AggregateException"/> made of nothing else.
    /// </summary>
    public static bool IsConflict(Exception ex)
    {
        return ex is AggregateException aggregate ? IsConflict(aggregate) : isConflictLeaf(ex);
    }

    private static bool isConflictLeaf(Exception ex)
    {
        return ex is ConcurrencyException or ExistingStreamIdCollisionException or DuplicateNaturalKeyException
               || isEfCoreConcurrencyFailure(ex);
    }

    // Wolverine.Http does not reference EF Core, so its optimistic concurrency failure is recognized by name: a
    // DbUpdateConcurrencyException, or a subclass of one
    private const string DbUpdateConcurrencyExceptionName = "Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException";

    private static bool isEfCoreConcurrencyFailure(Exception ex)
    {
        for (var type = ex.GetType(); type != null && type != typeof(Exception); type = type.BaseType)
        {
            if (type.FullName == DbUpdateConcurrencyExceptionName) return true;
        }

        return false;
    }

    /// <summary>
    /// GH-6619. Wraps an endpoint so a concurrency failure that escapes it answers 409 ProblemDetails, whichever
    /// endpoint it is: the conflict middleware only goes on the chains the mapping's filter selects. Innermost, so it
    /// sees what the generated code's own catch would have, and only before the response has started. An endpoint
    /// with error policies leaves the failure to them first, as the middleware does.
    /// </summary>
    internal static RequestDelegate AnswerConflicts(RequestDelegate inner, WolverineHttpOptions options) =>
        async context =>
        {
            try
            {
                await inner(context).ConfigureAwait(false);
            }
            catch (Exception e) when (!context.Response.HasStarted && IsConflict(e) &&
                                      HttpErrorPolicyExecution.ShouldHandleInEndpoint(e))
            {
                context.RequestServices?.GetService<ILoggerFactory>()?.CreateLogger(typeof(ConflictMapping))
                    .LogDebug(e, "Answering {Method} {Path} with a 409 for a concurrency failure",
                        context.Request.Method, context.Request.Path);

                var problem = ToProblemDetails(e, options);
                problem.Instance ??= context.Request.Path;
                await Results.Problem(problem).ExecuteAsync(context).ConfigureAwait(false);
            }
        };

    /// <summary>
    /// Shape the conflict response, using the factory registered through
    /// <see cref="WolverineHttpOptions.ConflictProblemDetailsFactory"/> when there is one and the default
    /// otherwise.
    /// </summary>
    public static ProblemDetails ToProblemDetails(Exception ex, WolverineHttpOptions options)
    {
        var problem = options.ConflictProblemDetailsFactory?.Invoke(ex) ?? ToProblemDetails(ex);
        problem.Status ??= ConflictStatusCode;
        return problem;
    }

    public static ProblemDetails ToProblemDetails(Exception ex)
    {
        return new ProblemDetails
        {
            Status = ConflictStatusCode,
            Title = "Conflict",
            // GH-6202: the message without the error reference line its exception ends with
            Detail = WolverineErrorReference.MessageForClients(ex)
        };
    }

    /// <summary>
    /// The default set of chains this mapping applies to: the ones that actually commit a unit of work, and
    /// so are the only ones that can raise a commit-time concurrency failure in the first place.
    /// </summary>
    public static bool IsTransactional(HttpChain chain) => chain.IsTransactional;

    /// <summary>
    /// GH-6549. The default set of chains the mapping applies to: the transactional chains, plus the endpoints that
    /// relay to message handlers through <see cref="Wolverine.IMessageBus" /> or <see cref="Wolverine.IMessageContext" />,
    /// such as <c>bus.InvokeAsync()</c> to a handler under <c>AutoApplyTransactions()</c>. The endpoint commits
    /// nothing itself, but the handler's concurrency failure comes back out of <c>InvokeAsync()</c>. A GET or QUERY
    /// endpoint that is not transactional is left out, as a read has nothing to conflict over (GH-6571).
    /// </summary>
    public static bool IsTransactionalOrRelaysToHandlers(HttpChain chain)
    {
        if (chain.IsTransactional) return true;

        return !chain.IsReadOnlyEndpoint() && chain.RelaysThroughMessageBus();
    }

    /// <summary>
    /// GH-6619. Can this endpoint write to a store, and so lose an optimistic concurrency race and answer 409? True
    /// for a transactional endpoint; one that takes <see cref="Wolverine.IMessageBus" /> or
    /// <see cref="Wolverine.IMessageContext" />; one that returns cascaded messages, side effects or storage actions;
    /// and one a persistence provider claims, because it takes a session, a <c>DbContext</c> or another store service,
    /// or loads through <c>[Entity]</c>, an aggregate, a saga, <c>[WriteModel]</c> or a DCB boundary. A <c>GET</c> or
    /// <c>QUERY</c> that only reads, which <c>AutoApplyTransactions()</c> leaves without a transaction (GH-6571), can't.
    /// The OpenAPI description lists the 409 on these endpoints.
    /// </summary>
    public static bool CanWriteToAStore(HttpChain chain, GenerationRules rules, IServiceContainer container)
    {
        if (chain.IsTransactional) return true;
        if (chain.IsSideEffectFreeRead()) return false;
        if (chain.RelaysThroughMessageBus()) return true;
        if (chain.ReturnsMoreThanItsResponseBody()) return true;

        return rules.OrderedPersistenceProviders().ProvidersClaiming(chain, container).Count > 0;
    }
}

/// <summary>
/// GH-4512. Applies the conflict middleware and stamps <c>ProducesProblem(409)</c> on the same chains, so the
/// OpenAPI document advertises the conflict and generated clients know to expect it. Previously a user
/// following the documented recipe had to hand-write this policy as a fourth separate piece.
/// </summary>
/// <remarks>
/// GH-5985. The middleware is applied here rather than through <c>WolverineHttpOptions.AddMiddleware</c>. Those
/// filters run before the chain policies, and <c>AutoApplyTransactions</c> and the store's operation policies are
/// chain policies that only then mark a chain transactional, so the default filter,
/// <see cref="ConflictMapping.IsTransactional" />, missed every chain they made transactional: a 500 for a
/// concurrency failure, with a 409 advertised. An <see cref="IHttpPolicy" /> runs after the chain policies, so the
/// middleware and the OpenAPI metadata see the same settled chain.
/// </remarks>
public class ConflictProblemPolicy : IHttpPolicy
{
    private readonly Func<HttpChain, bool> _filter;
    private readonly WolverineHttpOptions? _options;

    public ConflictProblemPolicy(Func<HttpChain, bool> filter)
    {
        _filter = filter;
    }

    /// <summary>
    /// GH-6619. With the options, the 409 is also described on every other endpoint that can write to a store
    /// (<see cref="ConflictMapping.CanWriteToAStore" />) while
    /// <see cref="WolverineHttpOptions.AnswerConcurrencyFailuresOnEveryEndpoint" /> is on, since those endpoints answer
    /// a concurrency failure with a 409 too
    /// </summary>
    public ConflictProblemPolicy(Func<HttpChain, bool> filter, WolverineHttpOptions options) : this(filter)
    {
        _options = options;
    }

    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        var matching = chains.Where(_filter).ToArray();

        // GH-6619. Every other endpoint answers a concurrency failure with a 409 as well (ConflictMapping.AnswerConflicts),
        // so the ones that can write to a store say so in OpenAPI. Read when the policy runs, after the user's settings
        if (_options is { AnswerConcurrencyFailuresOnEveryEndpoint: true })
        {
            foreach (var chain in chains.Except(matching))
            {
                if (ConflictMapping.CanWriteToAStore(chain, rules, container))
                {
                    chain.DescribesConflict = true;
                }
            }
        }

        if (matching.Length == 0) return;

        // The conflict middleware is only OnException handlers, which wrap the whole chain wherever it is applied.
        // GH-6013: AddType's parameter is annotated for the trimmer, so this typeof() keeps the OnException methods
        // in a native image. Moving the registration here from WolverineHttpOptions.AddMiddleware had dropped the
        // annotation that GH-5195 put on that path, and every native Wolverine.Http app refused the type at startup.
        // GH-6575. An endpoint with error policies gets the variant that leaves a conflict its policies will act on
        // to escape the endpoint, so a retry or a deferral to a message comes before the 409
        var plain = matching.Where(x => !x.MayUseErrorPolicies()).ToArray();
        if (plain.Length > 0)
        {
            var middleware = new MiddlewarePolicy();
            middleware.AddType(typeof(ConcurrencyExceptionMiddleware));
            middleware.Apply(plain, rules, container);
        }

        var yielding = matching.Where(x => x.MayUseErrorPolicies()).ToArray();
        if (yielding.Length > 0)
        {
            var middleware = new MiddlewarePolicy();
            middleware.AddType(typeof(ConcurrencyExceptionMiddlewareYieldingToErrorPolicies));
            middleware.Apply(yielding, rules, container);
        }

        foreach (var chain in matching)
        {
            // Described when the endpoint is built, so a 409 the endpoint declares itself is not listed twice
            chain.DescribesConflict = true;
        }
    }
}
