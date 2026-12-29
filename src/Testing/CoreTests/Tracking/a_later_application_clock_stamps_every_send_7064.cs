using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Tracking;

/// <summary>
/// GH-7064. A tracked session takes its start from the application's clock, and with
/// <c>IgnoreEnvelopesFromBeforeTheSession()</c> (GH-6555) it ignores an envelope whose <c>SentAt</c> is earlier. Every
/// way of sending stamps <c>SentAt</c> from that clock (GH-6821), so a session on a clock a year ahead still records its
/// own messages: <c>EndpointFor(...).SendAsync()</c>, the replay of <c>PlayScheduledMessagesAsync()</c>, which sends
/// through the same path, and <c>InvokeAsync()</c>.
/// </summary>
public class a_later_application_clock_stamps_every_send_7064 : IAsyncLifetime
{
    private static readonly DateTimeOffset OneYearAhead = DateTimeOffset.UtcNow.AddYears(1);

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Ping7064Handler));
                opts.Services.AddSingleton<TimeProvider>(new FixedClock7064(OneYearAhead));
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private static Uri queue => new("local://" + typeof(Ping7064).FullName!.ToLowerInvariant());

    private TrackedSessionConfiguration track() =>
        _host.TrackActivity().IgnoreEnvelopesFromBeforeTheSession().Timeout(10.Seconds());

    [Fact]
    public async Task send_async_is_recorded_as_ever()
    {
        var session = await track().ExecuteAndWaitAsync(c => c.SendAsync(new Ping7064()));

        session.Executed.MessagesOf<Ping7064>().Count().ShouldBe(1);
    }

    [Fact]
    public async Task endpoint_for_send_async_is_recorded()
    {
        var session = await track().ExecuteAndWaitAsync(c => c.EndpointFor(queue).SendAsync(new Ping7064()));

        session.Executed.MessagesOf<Ping7064>().Count().ShouldBe(1);
    }

    [Fact]
    public async Task endpoint_for_send_async_stamps_sent_at_from_the_application_clock()
    {
        var session = await track().ExecuteAndWaitAsync(c => c.EndpointFor(queue).SendAsync(new Ping7064()));

        session.Executed.SingleEnvelope<Ping7064>().SentAt.ShouldBe(OneYearAhead);
    }

    [Fact]
    public async Task invoke_async_is_recorded()
    {
        var session = await track().ExecuteAndWaitAsync(c => c.InvokeAsync(new Ping7064()));

        session.Executed.MessagesOf<Ping7064>().Count().ShouldBe(1);
    }

    [Fact]
    public async Task play_scheduled_messages_is_recorded()
    {
        var scheduled = await track()
            .ExecuteAndWaitAsync((Func<IMessageContext, ValueTask>)(c => c.ScheduleAsync(new Ping7064(), 1.Days())));

        var replay = await scheduled.PlayScheduledMessagesAsync(10.Seconds());

        replay.Executed.MessagesOf<Ping7064>().Count().ShouldBe(1);
    }
}

public record Ping7064;

public static class Ping7064Handler
{
    public static void Handle(Ping7064 _)
    {
    }
}

public class FixedClock7064(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
