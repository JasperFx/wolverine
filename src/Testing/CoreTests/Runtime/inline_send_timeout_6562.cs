using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Xunit;

namespace CoreTests.Runtime;

/// <summary>
/// GH-6562. Under ServerlessWithOutbox a request waits on the inline send of what it published after its transaction
/// committed. Nothing bounded that wait, so with the broker down a request took as long as the broker's client library
/// did to fail. DurabilitySettings.InlineSendTimeout bounds it, on by default in that mode, and has to stay below
/// OutboxStaleTime so that a durability pass never sends a row whose request is still waiting on it
/// </summary>
public class inline_send_timeout_6562
{
    [Fact]
    public void defaults_to_10_seconds_only_under_serverless_with_outbox()
    {
        new DurabilitySettings { Mode = DurabilityMode.ServerlessWithOutbox }.InlineSendTimeout.ShouldBe(10.Seconds());

        new DurabilitySettings { Mode = DurabilityMode.Serverless }.InlineSendTimeout.ShouldBeNull();
        new DurabilitySettings { Mode = DurabilityMode.Balanced }.InlineSendTimeout.ShouldBeNull();
        new DurabilitySettings { Mode = DurabilityMode.Solo }.InlineSendTimeout.ShouldBeNull();
    }

    [Fact]
    public void the_default_stays_below_a_short_outbox_stale_time()
    {
        var settings = new DurabilitySettings { Mode = DurabilityMode.ServerlessWithOutbox, OutboxStaleTime = 6.Seconds() };

        settings.InlineSendTimeout.ShouldBe(3.Seconds());
        Should.NotThrow(() => settings.ValidateInlineSendTimeout());
    }

    [Fact]
    public void an_explicit_value_wins_and_an_explicit_null_turns_it_off()
    {
        var settings = new DurabilitySettings { Mode = DurabilityMode.ServerlessWithOutbox, InlineSendTimeout = 3.Seconds() };
        settings.InlineSendTimeout.ShouldBe(3.Seconds());
        settings.EffectiveInlineSendTimeout.ShouldBe(3.Seconds());

        settings.InlineSendTimeout = null;
        settings.InlineSendTimeout.ShouldBeNull();
        settings.EffectiveInlineSendTimeout.ShouldBeNull();
    }

    [Fact]
    public void ignored_outside_serverless_with_outbox()
    {
        var settings = new DurabilitySettings { Mode = DurabilityMode.Balanced, InlineSendTimeout = 2.Hours() };

        settings.EffectiveInlineSendTimeout.ShouldBeNull();
        Should.NotThrow(() => settings.ValidateInlineSendTimeout());
    }

    [Fact]
    public async Task refuses_to_start_with_a_timeout_at_the_outbox_stale_time()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Durability.OutboxStaleTime = 30.Seconds();
                    opts.Durability.InlineSendTimeout = 30.Seconds();
                }).StartAsync(TestContext.Current.CancellationToken);
        });

        ex.Message.ShouldContain("InlineSendTimeout");
        ex.Message.ShouldContain("OutboxStaleTime");
    }

    [Fact]
    public async Task refuses_to_start_with_a_timeout_above_the_outbox_stale_time()
    {
        await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Durability.InlineSendTimeout = 2.Minutes();
                }).StartAsync(TestContext.Current.CancellationToken);
        });
    }

    [Fact]
    public async Task refuses_to_start_with_a_timeout_that_is_not_positive()
    {
        var ex = await Should.ThrowAsync<InvalidOperationException>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Durability.InlineSendTimeout = TimeSpan.Zero;
                }).StartAsync(TestContext.Current.CancellationToken);
        });

        ex.Message.ShouldContain("greater than zero");
    }

    [Fact]
    public async Task starts_with_a_timeout_below_the_outbox_stale_time()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.InlineSendTimeout = 59.Seconds();
            }).StartAsync(TestContext.Current.CancellationToken);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
