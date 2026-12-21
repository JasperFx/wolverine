using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Transports.Local;
using Xunit;

namespace CoreTests.Configuration;

/// <summary>
/// GH-6872. AndPauseProcessing() pauses the listener a failed message came from, and a buffered local queue cannot pause.
/// The policy used to be accepted in silence and the queue kept processing.
/// </summary>
public class pause_policy_on_buffered_local_queue_validation
{
    private static LocalQueue queue(string name, EndpointMode mode) => new(name) { Mode = mode };

    [Fact]
    public void names_the_buffered_local_queues_that_will_not_pause()
    {
        var warning = ListenerConfigurationValidator.PausePolicyWarning([
            queue("payments", EndpointMode.BufferedInMemory),
            queue("orders", EndpointMode.BufferedInMemory),
            queue("ledger", EndpointMode.Durable)
        ]);

        warning.ShouldNotBeNull();
        warning.ShouldContain("AndPauseProcessing()");
        warning.ShouldContain("'orders', 'payments'");
        warning.ShouldNotContain("ledger");

        // What to do about it
        warning.ShouldContain("UseDurableInbox()");
    }

    [Fact]
    public void says_nothing_when_every_local_queue_is_durable()
    {
        ListenerConfigurationValidator.PausePolicyWarning([
            queue("payments", EndpointMode.Durable)
        ]).ShouldBeNull();
    }

    [Fact]
    public void wolverines_own_local_queues_are_left_out()
    {
        var system = queue("replies", EndpointMode.BufferedInMemory);
        system.Role = EndpointRole.System;

        ListenerConfigurationValidator.PausePolicyWarning([system]).ShouldBeNull();
    }

    [Fact]
    public void a_pause_counts_as_a_pause_policy()
    {
        var rules = new PausePolicyHolder();
        rules.OnException<TimeoutException>().Requeue().AndPauseProcessing(1.Minutes());

        rules.Failures.AnyPausePolicies().ShouldBeTrue();
    }

    [Fact]
    public void a_policy_with_no_pause_does_not()
    {
        var rules = new PausePolicyHolder();
        rules.OnException<TimeoutException>().Requeue(3);
        rules.OnException<DivideByZeroException>().RetryWithCooldown(50.Milliseconds());

        rules.Failures.AnyPausePolicies().ShouldBeFalse();
    }

    [Fact]
    public async Task the_handler_graph_sees_a_global_pause_policy()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.OnException<TimeoutException>().Requeue().AndPauseProcessing(1.Minutes());
            }).StartAsync(TestContext.Current.CancellationToken);

        ((WolverineRuntime)host.Services.GetRequiredService<IWolverineRuntime>()).Handlers.AnyPausePolicies().ShouldBeTrue();
    }

    private class PausePolicyHolder : IWithFailurePolicies
    {
        public FailureRuleCollection Failures { get; } = new();
    }
}
