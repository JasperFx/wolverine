using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;

namespace Wolverine.Http;

public partial class HttpChain : IWithFailurePolicies
{
    /// <summary>
    ///     GH-6575. This endpoint's own error policies, consulted before the ones declared in
    ///     <c>MapWolverineEndpoints()</c> and the application-wide <c>opts.Policies.OnException()</c> rules. Use the
    ///     same <c>OnException&lt;T&gt;()</c> grammar as a message handler, in a <c>Configure(HttpChain)</c> method or an
    ///     <c>IHttpPolicy</c>, or the <c>[RetryNow]</c> and <c>[MaximumAttempts]</c> attributes. They apply only to
    ///     exceptions that escape the endpoint: its <c>OnException</c> methods have the first say.
    /// </summary>
    public FailureRuleCollection Failures { get; } = new();

    /// <summary>
    ///     GH-6575. This endpoint's total retry budget, overriding <see cref="WolverineHttpOptions.RetryBudget" />
    /// </summary>
    public TimeSpan? RetryBudget { get; set; }

    /// <summary>
    ///     GH-6575. The error policies that apply to this endpoint, settled when the endpoints are discovered. Null when
    ///     none do, and then the endpoint runs exactly as it always has.
    /// </summary>
    public HttpErrorPolicies? ErrorPolicies { get; private set; }

    private void applyFailurePolicyAttributes()
    {
        var attributes = Method.HandlerType.GetCustomAttributes(true)
            .Concat(Method.Method.GetCustomAttributes(true))
            .ToArray();

        foreach (var attribute in attributes.OfType<IFailurePolicyAttribute>())
        {
            attribute.Configure(this);
        }

        // After the retries the other attributes declare, whatever order they are written in
        foreach (var attribute in attributes.OfType<DeferToMessageOnAttribute>())
        {
            attribute.Configure(this);
        }
    }

    /// <summary>
    ///     Could this endpoint have error policies to run? Asked by the conflict mapping, which then leaves an exception
    ///     the policies may retry or answer for to escape the endpoint. Reads the rules as they are now.
    /// </summary>
    internal bool MayUseErrorPolicies()
    {
        if (Failures.Any() || _parent.HttpFailures?.Any() == true) return true;

        return _parent.ApplyGlobalErrorPolicies && _parent.Options.HandlerGraph.Failures
            .Any(rule => HttpErrorPolicies.sourcesOf(rule).Any(isActiveGlobally));
    }

    // A shared, application-wide rule turns the error policies on for an endpoint only with an action that does
    // something for a request. A Discard() there is left alone: the built-in rules discard message-only exceptions
    private static bool isActiveGlobally(IContinuationSource source) =>
        source is RetryInlineContinuation or IHttpContinuationSource;

    internal void ResolveErrorPolicies(ILogger logger)
    {
        // GH-6627. A message-only action declared on the endpoint is no longer refused: scheduled retries and requeues
        // are passed over for a request, and MoveToErrorQueue() lets the exception bubble up
        foreach (var source in Failures.SelectMany(HttpErrorPolicies.sourcesOf).OfType<DeferToMessageSource>().Distinct())
        {
            if (source.CannotApplyStatically(this) is { } problem)
            {
                throw new InvalidHttpErrorPolicyException(
                    $"HTTP endpoint {describeForErrors()} cannot defer its requests to a message: {problem}");
            }
        }

        if (!MayUseErrorPolicies())
        {
            ErrorPolicies = null;
            return;
        }

        var rules = new List<(FailureRule, HttpErrorPolicyLevel)>();
        rules.AddRange(Failures.Select(x => (x, HttpErrorPolicyLevel.Endpoint)));
        if (_parent.HttpFailures != null)
        {
            rules.AddRange(_parent.HttpFailures.Select(x => (x, HttpErrorPolicyLevel.Http)));
        }

        if (_parent.ApplyGlobalErrorPolicies)
        {
            rules.AddRange(_parent.Options.HandlerGraph.Failures.Select(x => (x, HttpErrorPolicyLevel.Global)));
        }

        var maximumAttempts = Failures.MaximumAttempts ?? _parent.HttpFailures?.MaximumAttempts;
        var budget = RetryBudget ?? _parent.RetryBudget;

        ErrorPolicies = new HttpErrorPolicies(this, rules, maximumAttempts, budget, logger);

        foreach (var (source, _) in ErrorPolicies.Continuations)
        {
            source.DescribeResponses(this);
        }
    }

    /// <summary>
    ///     At startup, once the message handlers are known: can every continuation of this endpoint's own rules answer
    ///     for it? A deferral to a message needs a handler for the message on a durable local queue.
    /// </summary>
    internal void AssertErrorPolicyContinuations(IWolverineRuntime runtime)
    {
        if (ErrorPolicies == null) return;

        foreach (var (source, level) in ErrorPolicies.Continuations)
        {
            if (source.CannotApplyTo(this, runtime) is not { } problem) continue;

            throw new InvalidHttpErrorPolicyException(
                $"The {level.ToString().ToLowerInvariant()} error policy action '{source.Description}' cannot apply to HTTP endpoint {describeForErrors()}: {problem}");
        }
    }

    private string describeForErrors()
    {
        return
            $"{_httpMethods.Join("/")} {RoutePattern?.RawText} ({Method.HandlerType.FullNameInCode()}.{Method.Method.Name}())";
    }
}
