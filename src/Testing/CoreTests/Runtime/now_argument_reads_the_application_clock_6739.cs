using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Runtime;

/// <summary>
///     GH-6739. The built-in <c>now</c> handler argument was generated as <c>DateTimeOffset.UtcNow</c>, so a registered
///     TimeProvider (a test's FakeTimeProvider, Bobcat's spec clock) never reached a handler written in the pure style.
/// </summary>
public class now_argument_reads_the_application_clock_6739
{
    private static readonly DateTimeOffset Frozen = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private static Task<IHost> startAsync(TimeProvider? clock)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(StampHandler6739));
                if (clock != null)
                {
                    opts.Services.AddSingleton(clock);
                }
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task a_datetimeoffset_now_argument_follows_a_registered_time_provider()
    {
        var clock = new FakeTimeProvider(Frozen);
        using var host = await startAsync(clock);

        var stamped = await host.MessageBus().InvokeAsync<Stamped6739>(new Stamp6739(), TestContext.Current.CancellationToken);
        stamped.Offset.ShouldBe(Frozen);
        stamped.DateTime.ShouldBe(Frozen.UtcDateTime);
        stamped.DateTime.Kind.ShouldBe(DateTimeKind.Utc);

        clock.Advance(1.Hours());
        stamped = await host.MessageBus().InvokeAsync<Stamped6739>(new Stamp6739(), TestContext.Current.CancellationToken);
        stamped.Offset.ShouldBe(Frozen.AddHours(1));
    }

    [Fact]
    public async Task without_a_registered_time_provider_now_is_the_real_clock()
    {
        using var host = await startAsync(null);

        var before = DateTimeOffset.UtcNow;
        var stamped = await host.MessageBus().InvokeAsync<Stamped6739>(new Stamp6739(), TestContext.Current.CancellationToken);
        var after = DateTimeOffset.UtcNow;

        stamped.Offset.ShouldBeInRange(before, after);
        stamped.DateTime.ShouldBeInRange(before.UtcDateTime, after.UtcDateTime);
    }

    [Fact]
    public async Task the_generated_code_reads_the_time_from_the_time_provider()
    {
        using var host = await startAsync(new FakeTimeProvider(Frozen));
        await host.MessageBus().InvokeAsync<Stamped6739>(new Stamp6739(), TestContext.Current.CancellationToken);

        var source = host.GetRuntime().Handlers.ChainFor<Stamp6739>()!.SourceCode!;
        source.ShouldContain(".GetUtcNow()");
        source.ShouldNotContain("DateTimeOffset.UtcNow");
    }
}

public record Stamp6739;

public record Stamped6739(DateTimeOffset Offset, DateTime DateTime);

#region sample_now_argument_from_the_time_provider

public static class StampHandler6739
{
    // Both come from the registered TimeProvider, so a test clock controls them
    public static Stamped6739 Handle(Stamp6739 command, DateTimeOffset now, DateTime today)
        => new(now, today);
}

#endregion
