using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.Runtime;
using Xunit;

namespace CoreTests.Runtime;

/// <summary>
/// GH-6449. Wolverine registers TimeProvider.System with TryAddSingleton, so a handler can take a TimeProvider argument
/// without the application registering one. A TimeProvider the application registers itself, before UseWolverine(),
/// inside it, or after it, still wins, and DurabilitySettings.Clock is always the same instance the handler is given.
/// </summary>
public class time_provider_is_registered_by_default_6449
{
    private static void configure(WolverineOptions opts)
    {
        opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(WhatTimeIsItHandler));
    }

    private static async Task<TimeProvider> handlerClockAsync(IHost host)
    {
        var answer = await host.MessageBus().InvokeAsync<ItIsThisTime>(new WhatTimeIsIt());
        return answer.Clock;
    }

    private static void clocksAgree(IHost host, TimeProvider expected, TimeProvider fromHandler)
    {
        fromHandler.ShouldBeSameAs(expected);
        host.Services.GetRequiredService<TimeProvider>().ShouldBeSameAs(expected);

        var runtime = (WolverineRuntime)host.Services.GetRequiredService<IWolverineRuntime>();
        runtime.DurabilitySettings.Clock.ShouldBeSameAs(expected);
    }

    [Fact]
    public async Task a_handler_taking_a_time_provider_gets_the_system_clock_with_nothing_registered()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(configure)
            .StartAsync(TestContext.Current.CancellationToken);

        var clock = await handlerClockAsync(host);

        clocksAgree(host, TimeProvider.System, clock);
    }

    [Fact]
    public async Task the_system_clock_is_registered_once_on_a_host_application_builder()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(configure);

        builder.Services.Count(x => x.ServiceType == typeof(TimeProvider)).ShouldBe(1);

        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);

        var clock = await handlerClockAsync(host);
        clocksAgree(host, TimeProvider.System, clock);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task an_application_clock_registered_before_use_wolverine_wins()
    {
        var fake = new FakeTimeProvider();

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureServices(services => services.AddSingleton<TimeProvider>(fake))
            .UseWolverine(configure)
            .StartAsync(TestContext.Current.CancellationToken);

        var clock = await handlerClockAsync(host);

        clocksAgree(host, fake, clock);
    }

    [Fact]
    public async Task an_application_clock_registered_inside_use_wolverine_wins()
    {
        var fake = new FakeTimeProvider();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                configure(opts);
                opts.Services.AddSingleton<TimeProvider>(fake);
            })
            .StartAsync(TestContext.Current.CancellationToken);

        var clock = await handlerClockAsync(host);

        clocksAgree(host, fake, clock);
    }

    [Fact]
    public async Task an_application_clock_registered_after_use_wolverine_wins()
    {
        var fake = new FakeTimeProvider();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(configure)
            .ConfigureServices(services => services.AddSingleton<TimeProvider>(fake))
            .StartAsync(TestContext.Current.CancellationToken);

        var clock = await handlerClockAsync(host);

        clocksAgree(host, fake, clock);
    }

    [Fact]
    public async Task an_application_clock_registered_before_use_wolverine_wins_on_a_host_application_builder()
    {
        var fake = new FakeTimeProvider();

        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<TimeProvider>(fake);
        builder.UseWolverine(configure);

        // Wolverine's TryAdd left the application's registration alone
        builder.Services.Count(x => x.ServiceType == typeof(TimeProvider)).ShouldBe(1);

        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);

        var clock = await handlerClockAsync(host);
        clocksAgree(host, fake, clock);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task an_application_clock_registered_after_use_wolverine_wins_on_a_host_application_builder()
    {
        var fake = new FakeTimeProvider();

        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(configure);
        builder.Services.AddSingleton<TimeProvider>(fake);

        using var host = builder.Build();
        await host.StartAsync(TestContext.Current.CancellationToken);

        var clock = await handlerClockAsync(host);
        clocksAgree(host, fake, clock);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}

public record WhatTimeIsIt;

public record ItIsThisTime(TimeProvider Clock);

public static class WhatTimeIsItHandler
{
    public static ItIsThisTime Handle(WhatTimeIsIt query, TimeProvider clock) => new(clock);
}
