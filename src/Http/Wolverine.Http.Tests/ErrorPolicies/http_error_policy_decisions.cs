using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.ErrorHandling;
using Xunit;

namespace Wolverine.Http.Tests.ErrorPolicies;

/// <summary>
///     GH-6575. How the shared error policy grammar reads for an exception that escaped an HTTP endpoint, without a
///     host: the actions it keeps, the order of precedence, the attempt cap and the retry budget.
/// </summary>
public class http_error_policy_decisions
{
    private sealed class Rules : IWithFailurePolicies, IEnumerable<FailureRule>
    {
        public FailureRuleCollection Failures { get; } = new();
        public IEnumerator<FailureRule> GetEnumerator() => Failures.GetEnumerator();
        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

    private readonly Rules theEndpointRules = new();
    private readonly Rules theHttpRules = new();
    private readonly Rules theGlobalRules = new();

    private HttpErrorPolicies policies(int? maximumAttempts = null, TimeSpan? budget = null)
    {
        var rules = theEndpointRules.Select(x => (x, HttpErrorPolicyLevel.Endpoint))
            .Concat(theHttpRules.Select(x => (x, HttpErrorPolicyLevel.Http)))
            .Concat(theGlobalRules.Select(x => (x, HttpErrorPolicyLevel.Global)))
            .ToList();

        return new HttpErrorPolicies(null!, rules, maximumAttempts, budget ?? 2.Seconds(), NullLogger.Instance);
    }

    private static HttpFailureDecision decide(HttpErrorPolicies policies, Exception e, int attempt,
        TimeSpan? elapsed = null, bool aborted = false, bool started = false)
        => policies.Decide(e, attempt, elapsed ?? TimeSpan.Zero, aborted, started);

    [Fact]
    public void no_rule_means_the_endpoint_handles_it_or_it_escapes()
    {
        decide(policies(), new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void retry_times_retries_then_stops()
    {
        theGlobalRules.OnException<DivideByZeroException>().RetryTimes(2);
        var p = policies();

        decide(p, new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Retry);
        decide(p, new DivideByZeroException(), 2).Kind.ShouldBe(HttpFailureActionKind.Retry);
        decide(p, new DivideByZeroException(), 3).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void retry_with_cooldown_carries_the_delay()
    {
        theGlobalRules.OnException<DivideByZeroException>().RetryWithCooldown(50.Milliseconds(), 100.Milliseconds());
        var p = policies();

        decide(p, new DivideByZeroException(), 1).Delay.ShouldBe(50.Milliseconds());
        decide(p, new DivideByZeroException(), 2).Delay.ShouldBe(100.Milliseconds());
    }

    [Fact]
    public void discard_means_let_the_exception_propagate()
    {
        theHttpRules.OnException<DivideByZeroException>().Discard();
        decide(policies(), new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Propagate);
    }

    [Fact]
    public void message_only_actions_are_passed_over_for_the_next_rule()
    {
        // As InvokeAsync() does: requeue, dead letter and scheduled retries have nothing to work on in a request
        theGlobalRules.OnException<DivideByZeroException>().Requeue();
        theGlobalRules.OnException<DivideByZeroException>().ScheduleRetry(1.Seconds());
        theGlobalRules.OnException<DivideByZeroException>().MoveToErrorQueue();
        theGlobalRules.OnException<DivideByZeroException>().RetryOnce();

        decide(policies(), new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Retry);
    }

    [Fact]
    public void only_message_only_actions_is_a_stop()
    {
        theGlobalRules.OnAnyException().MoveToErrorQueue();
        decide(policies(), new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void the_endpoint_rule_comes_before_the_http_rule_before_the_global_rule()
    {
        theGlobalRules.OnException<DivideByZeroException>().RespondWithProblemDetails(503);
        theHttpRules.OnException<DivideByZeroException>().RespondWithProblemDetails(429);
        theEndpointRules.OnException<DivideByZeroException>().RespondWithProblemDetails(418);

        decide(policies(), new DivideByZeroException(), 1).Source!.Description.ShouldContain("418");

        theEndpointRules.ShouldNotBeEmpty();
        var withoutEndpoint = new HttpErrorPolicies(null!,
            theHttpRules.Select(x => (x, HttpErrorPolicyLevel.Http))
                .Concat(theGlobalRules.Select(x => (x, HttpErrorPolicyLevel.Global))).ToList(), null, 2.Seconds(),
            NullLogger.Instance);
        decide(withoutEndpoint, new DivideByZeroException(), 1).Source!.Description.ShouldContain("429");
    }

    [Fact]
    public void an_exhausted_rule_hands_over_to_the_next_one_as_invoke_async_does()
    {
        theEndpointRules.OnException<DivideByZeroException>().RetryOnce();
        theEndpointRules.OnException<DivideByZeroException>().RespondWithProblemDetails(418);
        var p = policies();

        decide(p, new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Retry);
        decide(p, new DivideByZeroException(), 2).Kind.ShouldBe(HttpFailureActionKind.Respond);
    }

    [Fact]
    public void then_actions_run_once_the_retries_are_used_up()
    {
        theEndpointRules.OnException<DivideByZeroException>().RetryTimes(2).Then.RespondWithProblemDetails(503);
        var p = policies();

        decide(p, new DivideByZeroException(), 2).Kind.ShouldBe(HttpFailureActionKind.Retry);
        decide(p, new DivideByZeroException(), 3).Kind.ShouldBe(HttpFailureActionKind.Respond);
        decide(p, new DivideByZeroException(), 7).Kind.ShouldBe(HttpFailureActionKind.Respond);
    }

    [Fact]
    public void maximum_attempts_caps_the_retries()
    {
        theGlobalRules.OnException<DivideByZeroException>().RetryTimes(10);
        var p = policies(maximumAttempts: 2);

        decide(p, new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Retry);
        decide(p, new DivideByZeroException(), 2).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void maximum_attempts_moves_on_to_the_action_after_the_retries()
    {
        theEndpointRules.OnException<DivideByZeroException>().RetryTimes(10).Then.RespondWithProblemDetails(503);
        decide(policies(maximumAttempts: 2), new DivideByZeroException(), 2).Kind
            .ShouldBe(HttpFailureActionKind.Respond);
    }

    [Fact]
    public void a_cooldown_past_the_budget_ends_the_retries()
    {
        theEndpointRules.OnException<DivideByZeroException>().RetryWithCooldown(100.Milliseconds(), 1.Seconds());
        var p = policies(budget: 500.Milliseconds());

        decide(p, new DivideByZeroException(), 1, elapsed: 50.Milliseconds()).Kind.ShouldBe(HttpFailureActionKind.Retry);

        // 300ms in, and the next cooldown is a second
        decide(p, new DivideByZeroException(), 2, elapsed: 300.Milliseconds()).Kind.ShouldBe(HttpFailureActionKind.Stop);

        // 450ms in, and a 100ms cooldown is past the budget too
        decide(p, new DivideByZeroException(), 1, elapsed: 450.Milliseconds()).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void a_cooldown_past_the_budget_runs_the_next_action()
    {
        theEndpointRules.OnException<DivideByZeroException>().RetryWithCooldown(1.Seconds()).Then
            .RespondWithProblemDetails(503);

        decide(policies(budget: 500.Milliseconds()), new DivideByZeroException(), 1).Kind
            .ShouldBe(HttpFailureActionKind.Respond);
    }

    [Fact]
    public void nothing_is_retried_once_the_client_has_gone()
    {
        theEndpointRules.OnException<DivideByZeroException>().RetryTimes(3);
        decide(policies(), new DivideByZeroException(), 1, aborted: true).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void nothing_is_retried_once_the_response_has_started()
    {
        theEndpointRules.OnException<DivideByZeroException>().RetryTimes(3);
        decide(policies(), new DivideByZeroException(), 1, started: true).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void filters_on_the_exception_apply()
    {
        theEndpointRules.OnException<InvalidOperationException>(e => e.Message.Contains("transient")).RetryOnce();
        var p = policies();

        decide(p, new InvalidOperationException("transient"), 1).Kind.ShouldBe(HttpFailureActionKind.Retry);
        decide(p, new InvalidOperationException("permanent"), 1).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void scheduled_retries_and_requeues_declared_for_http_are_passed_over()
    {
        // GH-6627. Not refused any more: passed over for the next rule, exactly as in the shared rules
        theEndpointRules.OnException<DivideByZeroException>().ScheduleRetry(1.Seconds());
        theHttpRules.OnException<DivideByZeroException>().Requeue();
        theGlobalRules.OnException<DivideByZeroException>().RetryOnce();

        decide(policies(), new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Retry);
    }

    [Fact]
    public void move_to_error_queue_on_the_endpoint_decides_and_lets_the_exception_bubble()
    {
        // GH-6627. The per-command opt-out from an application-wide retry: no retry, and the endpoint's own handling
        // (the 409 conflict mapping, OnCommitFailed) answers
        theEndpointRules.OnException<DivideByZeroException>().MoveToErrorQueue();
        theGlobalRules.OnException<DivideByZeroException>()
            .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds())
            .Then.ScheduleRetry(5.Seconds())
            .Then.MoveToErrorQueue();

        var p = policies();
        decide(p, new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void move_to_error_queue_in_map_wolverine_endpoints_decides_too()
    {
        theHttpRules.OnException<DivideByZeroException>().MoveToErrorQueue();
        theGlobalRules.OnException<DivideByZeroException>().RetryOnce();

        decide(policies(), new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void move_to_error_queue_in_the_shared_rules_is_still_passed_over()
    {
        theGlobalRules.OnException<DivideByZeroException>().MoveToErrorQueue();
        theGlobalRules.OnException<DivideByZeroException>().RetryOnce();

        decide(policies(), new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Retry);
    }

    [Fact]
    public void discard_on_the_endpoint_still_propagates()
    {
        theEndpointRules.OnException<DivideByZeroException>().Discard();
        theGlobalRules.OnException<DivideByZeroException>().RetryOnce();

        decide(policies(), new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Propagate);
    }

    [Fact]
    public void the_global_retry_then_schedule_then_error_queue_chain_retries_then_stops_for_http()
    {
        theGlobalRules.OnException<DivideByZeroException>()
            .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds())
            .Then.ScheduleRetry(5.Seconds())
            .Then.MoveToErrorQueue();
        var p = policies();

        decide(p, new DivideByZeroException(), 1).Kind.ShouldBe(HttpFailureActionKind.Retry);
        decide(p, new DivideByZeroException(), 2).Kind.ShouldBe(HttpFailureActionKind.Retry);
        decide(p, new DivideByZeroException(), 3).Kind.ShouldBe(HttpFailureActionKind.Stop);
    }

    [Fact]
    public void deferral_declared_for_every_endpoint_is_refused()
    {
        theHttpRules.OnException<DivideByZeroException>().DeferToMessage();

        Should.Throw<InvalidHttpErrorPolicyException>(() =>
                HttpErrorPolicies.AssertNoDeferral(theHttpRules.Failures, "MapWolverineEndpoints()"))
            .Message.ShouldContain("Declare it on those endpoints instead");
    }

    [Fact]
    public void an_http_continuation_on_a_message_handler_dead_letters()
    {
        new DeferToMessageSource().Build(new DivideByZeroException(), new Envelope())
            .GetType().Name.ShouldBe("MoveToErrorQueue");
    }
}
