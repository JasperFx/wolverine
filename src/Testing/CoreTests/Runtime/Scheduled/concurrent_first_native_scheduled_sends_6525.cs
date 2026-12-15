using System.Reflection;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime;
using Wolverine.Runtime.Scheduled;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Runtime.Scheduled;

/// <summary>
/// GH-6525. WolverineRuntime.NativeScheduled was built lazily with ??=, so concurrent first scheduled sends could each
/// build one. A transport sender keeps the instance it resolved and binds the broker's handle there; a message
/// remembered in an instance that lost the race was invisible to cancelling, which then silently did nothing while the
/// broker still delivered the message.
/// </summary>
public class concurrent_first_native_scheduled_sends_6525 : IAsyncLifetime
{
    private const int Threads = 16;
    private const int Rounds = 20;

    private static readonly FieldInfo theRegistryField =
        typeof(WolverineRuntime).GetField("_nativeScheduled", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishMessage<PartnerNotice>().To("stub://partner6525");
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task every_concurrent_first_scheduled_send_can_be_cancelled()
    {
        var runtime = (WolverineRuntime)theHost.GetRuntime();

        for (var round = 0; round < Rounds; round++)
        {
            // Back to "nothing scheduled natively yet" for each round, so every round races the first access
            theRegistryField.SetValue(runtime, null);

            var canceller = new native_scheduled_cancellation_seam.FakeCanceller();
            var scheduled = new IScheduledMessage[Threads];
            using var barrier = new Barrier(Threads);

            var threads = Enumerable.Range(0, Threads).Select(i => new Thread(() =>
            {
                barrier.SignalAndWait();

                // What a transport sender does: resolve the registry once, schedule, then bind the broker's handle
                // to the registry it resolved
                var registry = runtime.NativeScheduled;
                var bus = theHost.MessageBus();
                var sent = bus.ScheduleWithCancellationAsync(new PartnerNotice($"{round}-{i}"), 1.Hours())
                    .GetAwaiter().GetResult();
                scheduled[i] = sent;

                bindAsync(registry, sent, (long)i, canceller).GetAwaiter().GetResult();
            })).ToArray();

            foreach (var thread in threads) thread.Start();
            foreach (var thread in threads) thread.Join();

            for (var i = 0; i < Threads; i++)
            {
                var result = await scheduled[i].CancelAsync(TestContext.Current.CancellationToken);
                result.Cancelled.ShouldBe(1, $"scheduled send {i} in round {round} could not be cancelled: {result}");
            }

            canceller.Cancelled.Count.ShouldBe(Threads);
        }
    }

    private static Task bindAsync(NativeScheduledMessages registry, IScheduledMessage scheduled, object handle,
        native_scheduled_cancellation_seam.FakeCanceller canceller)
    {
        var envelope = new Envelope
        {
            Id = scheduled.EnvelopeIds.Single(),
            ScheduledTime = scheduled.ScheduledTime,
            Destination = new Uri("stub://partner6525"),
            MessageType = "partner-notice",
            ContentType = "application/json",
            Data = "{}"u8.ToArray()
        };

        return registry.BindAsync(envelope, handle, canceller, CancellationToken.None);
    }
}
