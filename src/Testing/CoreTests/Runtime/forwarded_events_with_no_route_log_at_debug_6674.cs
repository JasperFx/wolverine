using CoreTests.Runtime.WorkerQueues;
using JasperFx.Events;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Runtime;
using Xunit;

namespace CoreTests.Runtime;

/// <summary>
///     GH-6674. With <c>UseFastEventForwarding</c>, every event a session appends is published to Wolverine wrapped in the
///     store's <c>Event&lt;T&gt;</c>, and most have no handler because only projections read them. Each one logged
///     <c>info: No routes can be determined for Event`1#…</c>: noise at Information, naming the wrapper rather than the
///     event. An event with no route now logs at Debug, named for its event type and with the event's id. Any other
///     message with no route is unchanged. The forwarding listeners of Marten, Polecat and Fisher all publish through
///     <see cref="IMessageBus.PublishAsync{T}" />, which is what these tests drive.
/// </summary>
public class forwarded_events_with_no_route_log_at_debug_6674 : IAsyncLifetime
{
    private readonly RecordingLoggerProvider theLogs = new();
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.Mode = DurabilityMode.Solo;
            })
            .ConfigureLogging(x => x.ClearProviders().SetMinimumLevel(LogLevel.Debug).AddProvider(theLogs))
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private RecordingLoggerProvider.LogRecord[] noRouteRecords()
        => theLogs.Records.Where(x => x.Message.StartsWith("No routes can be determined")).ToArray();

    [Fact]
    public async Task an_event_with_no_route_logs_at_debug_named_for_the_event_type()
    {
        var e = new Event<CartWasAbandoned>(new CartWasAbandoned()) { Id = Guid.NewGuid() };

        await theHost.MessageBus().PublishAsync(e);

        var record = noRouteRecords().ShouldHaveSingleItem();
        record.Level.ShouldBe(LogLevel.Debug);
        record.Message.ShouldBe($"No routes can be determined for event {nameof(CartWasAbandoned)}#{e.Id}");
        record.Message.ShouldNotContain("Event`1");
    }

    [Fact]
    public async Task any_other_message_with_no_route_still_logs_at_information()
    {
        await theHost.MessageBus().PublishAsync(new CartWasAbandoned());

        var record = noRouteRecords().ShouldHaveSingleItem();
        record.Level.ShouldBe(LogLevel.Information);
        record.Message.ShouldStartWith($"No routes can be determined for {nameof(CartWasAbandoned)}#");
    }
}

public record CartWasAbandoned;
