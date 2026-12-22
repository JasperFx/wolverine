using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;

namespace Wolverine.Http;

/// <summary>
///     GH-6575. Where an error policy rule that applies to an HTTP endpoint was declared. The order of the values is the
///     order of precedence: the endpoint's own rules are consulted first, then the ones declared in
///     <c>MapWolverineEndpoints()</c>, then the application-wide <c>opts.Policies.OnException()</c> rules.
/// </summary>
public enum HttpErrorPolicyLevel
{
    /// <summary>On the endpoint itself: an attribute, its <c>Configure(HttpChain)</c> method or an <c>IHttpPolicy</c></summary>
    Endpoint,

    /// <summary>In <c>MapWolverineEndpoints(opts => opts.OnException...)</c>, for every HTTP endpoint</summary>
    Http,

    /// <summary>The shared <c>opts.Policies.OnException()</c> rules that message handlers use too</summary>
    Global
}

internal enum HttpFailureActionKind
{
    /// <summary>
    ///     Nothing for the error policies to do: the endpoint's own exception handling (the 409 conflict mapping, an
    ///     <c>OnCommitFailed</c> method) answers, or the exception escapes the endpoint as it always did
    /// </summary>
    Stop,

    /// <summary>Run the request again, from the start, on a fresh unit of work</summary>
    Retry,

    /// <summary>Answer with an <see cref="IHttpContinuationSource" />, such as deferring the request to a message</summary>
    Respond,

    /// <summary><c>Discard()</c>: let the exception propagate out of the endpoint, past its conflict mapping</summary>
    Propagate
}

internal readonly record struct HttpFailureDecision(
    HttpFailureActionKind Kind,
    TimeSpan Delay = default,
    IHttpContinuationSource? Source = null)
{
    public static readonly HttpFailureDecision Stop = new(HttpFailureActionKind.Stop);
    public static readonly HttpFailureDecision Propagate = new(HttpFailureActionKind.Propagate);
}

/// <summary>
///     GH-6575. The error policies that apply to one HTTP endpoint, in order of precedence, and the decision they make
///     about an exception that escaped the endpoint. Settled when the endpoints are discovered.
/// </summary>
/// <remarks>
///     A rule is read the way <c>IMessageBus.InvokeAsync()</c> reads it: the first rule that matches the exception
///     and offers an action for this attempt decides. Only the actions with a meaning for a request count -- a retry,
///     <c>Discard()</c> (let the exception propagate) and the HTTP continuations such as <c>DeferToMessage()</c>. A
///     rule whose action only means something for a message (requeue, scheduled retry, pausing a listener) is logged
///     and passed over, wherever it was declared, and so is a rule that has run out of attempts. Nothing is refused at
///     startup for it (GH-6627).
///     <para>
///     GH-6627. <c>MoveToErrorQueue()</c> declared for HTTP (on the endpoint or in <c>MapWolverineEndpoints()</c>) means
///     "let the exception bubble up": it decides, so no later rule -- an application-wide retry, say -- runs, and the
///     endpoint answers as it would with no policy (the 409 conflict mapping, <c>OnCommitFailed</c>). In the shared
///     rules it is passed over like the other message-only actions. <c>Discard()</c> differs: it lets the exception
///     propagate past the endpoint's own handling.
///     </para>
/// </remarks>
public sealed class HttpErrorPolicies
{
    private readonly IReadOnlyList<(FailureRule Rule, HttpErrorPolicyLevel Level)> _rules;
    private readonly ILogger _logger;

    internal HttpErrorPolicies(HttpChain chain, IReadOnlyList<(FailureRule Rule, HttpErrorPolicyLevel Level)> rules,
        int? maximumAttempts, TimeSpan retryBudget, ILogger logger)
    {
        Chain = chain;
        _rules = rules;
        MaximumAttempts = maximumAttempts;
        RetryBudget = retryBudget;
        _logger = logger;

        Continuations = rules
            .SelectMany(x => sourcesOf(x.Rule).Select(source => (source, x.Level)))
            .Where(x => x.source is IHttpContinuationSource)
            .Select(x => ((IHttpContinuationSource)x.source, x.Level))
            .Distinct()
            .ToArray();

        Retries = rules.SelectMany(x => sourcesOf(x.Rule)).Any(x => x is RetryInlineContinuation);
    }

    public HttpChain Chain { get; }

    /// <summary>The rules that apply to this endpoint, most specific first</summary>
    public IReadOnlyList<(FailureRule Rule, HttpErrorPolicyLevel Level)> Rules => _rules;

    /// <summary>The cap on the number of times a request is attempted, retries included. Null for no cap.</summary>
    public int? MaximumAttempts { get; }

    /// <summary>
    ///     The total time a request may spend on retries, its attempts and cooldowns together. A cooldown that would run
    ///     past it ends the retries early.
    /// </summary>
    public TimeSpan RetryBudget { get; }

    /// <summary>Can a request to this endpoint be retried at all?</summary>
    public bool Retries { get; }

    internal IReadOnlyList<(IHttpContinuationSource Source, HttpErrorPolicyLevel Level)> Continuations { get; }

    /// <summary>
    ///     Does a retry or a continuation need to read the request body again? The body is then buffered.
    /// </summary>
    internal bool ReadsRequestBodyAgain => Retries || Continuations.Count > 0;

    internal static IEnumerable<IContinuationSource> sourcesOf(FailureRule rule)
    {
        foreach (var slot in rule)
        {
            foreach (var source in slot.Sources) yield return source;
        }

        if (rule.InfiniteSlot != null)
        {
            foreach (var source in rule.InfiniteSlot.Sources) yield return source;
        }
    }

    private static IEnumerable<FailureSlot> slotsFrom(FailureRule rule, int attempt)
    {
        foreach (var slot in rule)
        {
            if (slot.Attempt >= attempt) yield return slot;
        }

        if (rule.InfiniteSlot != null) yield return rule.InfiniteSlot;
    }

    private static FailureSlot? slotFor(FailureRule rule, int attempt)
    {
        foreach (var slot in rule)
        {
            if (slot.Attempt == attempt) return slot;
        }

        return rule.InfiniteSlot;
    }

    /// <summary>
    ///     Decide what to do about an exception on the given attempt (1 for the first)
    /// </summary>
    /// <param name="exception">The exception that escaped the endpoint, or is about to</param>
    /// <param name="attempt">1 for the request's first attempt</param>
    /// <param name="elapsed">How long the request has spent on its attempts so far</param>
    /// <param name="aborted">Has the client gone away?</param>
    /// <param name="responseStarted">Has this attempt already started writing the response?</param>
    internal HttpFailureDecision Decide(Exception exception, int attempt, TimeSpan elapsed, bool aborted,
        bool responseStarted)
    {
        // Nothing can be retried or answered differently once the response is on the wire, or nobody is listening
        if (aborted || responseStarted) return HttpFailureDecision.Stop;

        var canRetry = MaximumAttempts is not { } maximum || attempt < maximum;

        if (canRetry)
        {
            foreach (var (rule, level) in _rules)
            {
                if (!rule.Match.Matches(exception)) continue;

                // GH-6899. The handler already ran this rule's retries inside InvokeAsync(), so only what the rule does
                // after its retries is left for the endpoint
                if (retriesAlreadyRan(exception, level))
                {
                    if (terminalActionOf(rule, level, attempt) is { } terminal) return terminal;
                    continue;
                }

                // Out of attempts: like InvokeAsync(), the next rule gets its turn
                var slot = slotFor(rule, attempt);
                if (slot == null) continue;

                foreach (var source in slot.Sources)
                {
                    switch (source)
                    {
                        case RetryInlineContinuation retry:
                            var delay = retry.EffectiveDelay(attempt);
                            if (elapsed + delay <= RetryBudget)
                            {
                                return new HttpFailureDecision(HttpFailureActionKind.Retry, delay);
                            }

                            _logger.LogInformation(
                                "A retry of {Route} after {Exception} would run past the retry budget of {Budget}, so the retries end after attempt {Attempt}",
                                Chain?.RoutePattern?.RawText, exception.GetType().Name, RetryBudget, attempt);

                            return afterRetries(exception, attempt);

                        case IHttpContinuationSource http:
                            return new HttpFailureDecision(HttpFailureActionKind.Respond, Source: http);

                        default:
                            if (source == DiscardEnvelopeSource.Instance) return HttpFailureDecision.Propagate;

                            // GH-6627. Declared for HTTP, "move to the error queue" means let it bubble: it decides
                            if (letsTheExceptionBubble(source, level)) return HttpFailureDecision.Stop;

                            logMessageOnlyAction(source, exception);
                            break;
                    }
                }
            }

            return HttpFailureDecision.Stop;
        }

        return afterRetries(exception, attempt);
    }

    /// <summary>
    ///     The retries are over, whether the attempts ran out or the budget did: the next action the rules have after
    ///     their retries runs, or nothing does
    /// </summary>
    private HttpFailureDecision afterRetries(Exception exception, int attempt)
    {
        foreach (var (rule, level) in _rules)
        {
            if (!rule.Match.Matches(exception)) continue;

            if (terminalActionOf(rule, level, attempt) is { } terminal) return terminal;
        }

        return HttpFailureDecision.Stop;
    }

    /// <summary>
    ///     The first action of <paramref name="rule" /> from <paramref name="attempt" /> on that ends the request rather
    ///     than running it again: an HTTP response, <c>Discard()</c>, or <c>MoveToErrorQueue()</c> declared for HTTP.
    ///     Null when the rule has none
    /// </summary>
    private static HttpFailureDecision? terminalActionOf(FailureRule rule, HttpErrorPolicyLevel level, int attempt)
    {
        foreach (var slot in slotsFrom(rule, attempt))
        {
            foreach (var source in slot.Sources)
            {
                if (source is IHttpContinuationSource http)
                {
                    return new HttpFailureDecision(HttpFailureActionKind.Respond, Source: http);
                }

                if (source == DiscardEnvelopeSource.Instance) return HttpFailureDecision.Propagate;

                if (letsTheExceptionBubble(source, level)) return HttpFailureDecision.Stop;
            }
        }

        return null;
    }

    /// <summary>
    ///     GH-6899. An application-wide rule's retries are passed over for an exception that an inline invocation
    ///     (<c>IMessageBus.InvokeAsync()</c> in the endpoint) threw back after the message handler's error policies, the
    ///     same application-wide rules among them, were done with it. Running the request again would start the
    ///     handler's retries over: one <c>RetryTimes(2)</c> would run the handler nine times. What the rule does after
    ///     its retries (an HTTP response, <c>Discard()</c>) still applies, as do the endpoint's own rules and the ones
    ///     declared in <c>MapWolverineEndpoints()</c>, retries included
    /// </summary>
    private static bool retriesAlreadyRan(Exception exception, HttpErrorPolicyLevel level)
        => level == HttpErrorPolicyLevel.Global && InlineFailures.PoliciesWereApplied(exception);

    /// <summary>
    ///     GH-6627. <c>MoveToErrorQueue()</c> declared for HTTP, on the endpoint or in <c>MapWolverineEndpoints()</c>: the
    ///     request has no error queue, so the exception bubbles up to the endpoint's own handling, and no later rule runs
    /// </summary>
    private static bool letsTheExceptionBubble(IContinuationSource source, HttpErrorPolicyLevel level)
        => source is MoveToErrorQueueSource && level != HttpErrorPolicyLevel.Global;

    private void logMessageOnlyAction(IContinuationSource source, Exception exception)
    {
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "The error policy action '{Action}' for {Exception} only applies to message handlers, so it is ignored for HTTP endpoint {Route}",
                source.Description, exception.GetType().Name, Chain?.RoutePattern?.RawText);
        }
    }

    /// <summary>
    ///     <c>DeferToMessage()</c> turns a request into a message, which only works for an endpoint whose request type has
    ///     a message handler on a durable local queue. So it is declared on those endpoints, never for all of them.
    /// </summary>
    internal static void AssertNoDeferral(FailureRuleCollection rules, string where)
    {
        foreach (var rule in rules)
        {
            if (!sourcesOf(rule).Any(x => x is DeferToMessageSource)) continue;

            throw new InvalidHttpErrorPolicyException(
                $"The error policy '{rule}' in {where} defers requests to a message, which only an endpoint whose request is a message can do. Declare it on those endpoints instead: [DeferToMessageOn], a Configure(HttpChain) method or an IHttpPolicy that picks them.");
        }
    }

    public override string ToString()
    {
        var rules = _rules.Select(x => $"{x.Level}: {x.Rule}").Join("; ");
        return $"HTTP error policies for {Chain?.RoutePattern?.RawText}: {rules}";
    }
}

/// <summary>
///     GH-6575. An error policy on an HTTP endpoint that cannot work there, found at startup: a deferral to a message
///     (<c>DeferToMessage()</c>, <c>[DeferToMessageOn]</c>) that the endpoint or the application cannot honour
/// </summary>
public class InvalidHttpErrorPolicyException : Exception
{
    public InvalidHttpErrorPolicyException(string message) : base(message)
    {
        HelpLink = WolverineErrorReference.For("invalid-http-error-policy-exception");
    }

    /// <summary>The message, with a last line linking to this exception's page in the Wolverine error reference (GH-6186, GH-6634).</summary>
    public override string Message => ExceptionHelpLink.AppendTo(base.Message, HelpLink);
}
