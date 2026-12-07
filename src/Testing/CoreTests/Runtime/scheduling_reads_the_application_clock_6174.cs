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
/// GH-6174. An application that registers its own TimeProvider computes its timers from that clock, so Wolverine has to
/// decide from the same clock whether one is due. It decided from DateTimeOffset.UtcNow instead: with a test clock frozen
/// at a date in the real past, every timer computed from it was already "due", so the message ran inside the act that
/// scheduled it, and there was nothing left for the test to play when it moved its clock forward.
/// </summary>
public class scheduling_reads_the_application_clock_6174
{
    // A date in the real past, as a spec's GivenTheTimeIs(...) often is
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private static async Task<IHost> hostAsync(FakeTimeProvider clock, bool durable)
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(StartTrialHandler))
                    .IncludeType(typeof(ExpireTrialHandler));

                if (durable)
                {
                    opts.Policies.UseDurableLocalQueues();
                }

                opts.Services.AddSingleton<TimeProvider>(clock);
            }).StartAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_message_scheduled_for_the_application_clocks_future_is_scheduled_not_sent(bool durable)
    {
        var clock = new FakeTimeProvider(Start);
        using var host = await hostAsync(clock, durable);

        var session = await host.InvokeMessageAndWaitAsync(new StartTrial("one"));

        // Scheduled five days out on the application's clock, so it has not run, although that time is long gone on
        // the real clock
        session.Scheduled.SingleMessage<ExpireTrial>().Name.ShouldBe("one");
        session.Executed.MessagesOf<ExpireTrial>().ShouldBeEmpty();

        // It runs once the test moves its clock past it, and not before
        session = await session.PlayScheduledMessagesAsync(advanceBy: 4.Days());
        session.Executed.MessagesOf<ExpireTrial>().ShouldBeEmpty();

        session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Days());
        session.Executed.SingleMessage<ExpireTrial>().Name.ShouldBe("one");
    }

    [Fact]
    public async Task scheduling_from_the_bus_reads_the_application_clock_too()
    {
        var clock = new FakeTimeProvider(Start);
        using var host = await hostAsync(clock, durable: false);

        var session = await host.TrackActivity()
            .ExecuteAndWaitAsync(c => c.ScheduleAsync(new ExpireTrial("two"), clock.GetUtcNow().AddHours(1)).AsTask());

        session.Scheduled.SingleMessage<ExpireTrial>().Name.ShouldBe("two");
        session.Executed.MessagesOf<ExpireTrial>().ShouldBeEmpty();

        session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Hours());
        session.Executed.SingleMessage<ExpireTrial>().Name.ShouldBe("two");
    }

    [Fact]
    public async Task a_time_already_passed_on_the_application_clock_is_sent_right_away()
    {
        // GH-5676 still holds, on the application's clock
        var clock = new FakeTimeProvider(Start);
        using var host = await hostAsync(clock, durable: false);

        var session = await host.TrackActivity()
            .ExecuteAndWaitAsync(c => c.ScheduleAsync(new ExpireTrial("three"), clock.GetUtcNow().AddMinutes(-1)).AsTask());

        session.Executed.SingleMessage<ExpireTrial>().Name.ShouldBe("three");
    }

    [Fact]
    public void delivery_options_judge_a_scheduled_time_by_the_clock_they_are_given()
    {
        var options = new DeliveryOptions { ScheduledTime = Start.AddDays(5) };

        var envelope = new Envelope(new ExpireTrial("four"));
        options.Override(envelope, Start);
        envelope.Status.ShouldBe(EnvelopeStatus.Scheduled);

        var late = new Envelope(new ExpireTrial("five"));
        options.Override(late, Start.AddDays(6));
        late.Status.ShouldNotBe(EnvelopeStatus.Scheduled);
    }

    [Fact]
    public void a_delay_counts_from_the_clock_delivery_options_are_given()
    {
        var options = new DeliveryOptions { ScheduleDelay = 5.Minutes() };

        var envelope = new Envelope(new ExpireTrial("six"));
        options.Override(envelope, Start);

        envelope.ScheduledTime.ShouldBe(Start.AddMinutes(5));
        envelope.Status.ShouldBe(EnvelopeStatus.Scheduled);
    }
}

public record StartTrial(string Name);

public record ExpireTrial(string Name);

public static class StartTrialHandler
{
    // The application reads time through TimeProvider
    public static ScheduledMessage<ExpireTrial> Handle(StartTrial command, TimeProvider clock)
        => new ExpireTrial(command.Name).ScheduledAt(clock.GetUtcNow().AddDays(5));
}

public static class ExpireTrialHandler
{
    public static void Handle(ExpireTrial message)
    {
    }
}
