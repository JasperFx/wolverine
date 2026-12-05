using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Xunit;

namespace CoreTests.Runtime.Scheduled;

/// <summary>
/// GH-3475 (spike). A transport that supports native cancellation binds the broker's handle and itself to the message
/// once it has scheduled it, and the bus cancels through it. A fake canceller stands in for Azure Service Bus
/// </summary>
public class native_scheduled_cancellation_seam : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<PartnerNotice>().To("stub://partner3475");
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task cancels_through_the_bound_canceller()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new PartnerNotice("1"), 1.Hours());

        var registry = ((WolverineRuntime)theHost.GetRuntime()).NativeScheduled;
        var canceller = new FakeCanceller();

        // What the transport does once the broker answers with its handle
        var envelope = new Envelope { Id = scheduled.EnvelopeIds.Single(), ScheduledTime = scheduled.ScheduledTime,
            Destination = new Uri("stub://partner3475") };
        registry.Bind(envelope, 42L, canceller);

        var result = await scheduled.CancelAsync(TestContext.Current.CancellationToken);
        result.Cancelled.ShouldBe(1);
        canceller.Cancelled.ShouldBe([42L]);

        // Forgotten once cancelled, so asking again is too late
        (await scheduled.CancelAsync(TestContext.Current.CancellationToken)).TooLate.ShouldBe(1);
    }

    [Fact]
    public async Task a_broker_that_no_longer_has_it_is_too_late()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new PartnerNotice("2"), 1.Hours());

        var registry = ((WolverineRuntime)theHost.GetRuntime()).NativeScheduled;
        var envelope = new Envelope { Id = scheduled.EnvelopeIds.Single(), ScheduledTime = scheduled.ScheduledTime,
            Destination = new Uri("stub://partner3475") };
        registry.Bind(envelope, 7L, new FakeCanceller { Answer = false });

        var result = await scheduled.CancelAsync(TestContext.Current.CancellationToken);
        result.Cancelled.ShouldBe(0);
        result.TooLate.ShouldBe(1);
    }

    [Fact]
    public async Task not_yet_sent_to_the_broker_is_not_cancellable()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new PartnerNotice("3"), 1.Hours());

        // Remembered when routed, but no handle bound yet, and the stub sender cannot cancel
        var result = await scheduled.CancelAsync(TestContext.Current.CancellationToken);
        result.NotCancellable.ShouldBe(1);
    }

    public class FakeCanceller : ISupportNativeScheduledCancellation
    {
        public readonly List<long> Cancelled = new();
        public bool Answer { get; set; } = true;

        public Task<bool> TryCancelScheduledAsync(NativeScheduledMessage message, CancellationToken token)
        {
            if (Answer) Cancelled.Add((long)message.NativeHandle!);
            return Task.FromResult(Answer);
        }
    }
}
