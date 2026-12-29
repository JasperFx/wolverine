using System.Diagnostics;
using System.Text.Json;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Producer;
using Azure.Storage.Blobs;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

public class listening_to_the_emulator : IAsyncLifetime
{
    private readonly string theRun = Guid.NewGuid().ToString("N");
    private readonly BlobContainerClient theCheckpoints = Checkpoints.NewContainer();
    private readonly DateTimeOffset theStart = DateTimeOffset.UtcNow;

    // Stopped after the test whether it passed or not, or a failed test's host would handle the next test's events
    private readonly List<IHost> _running = [];

    private EventHubProducerClient theProducer = null!;

    public async ValueTask InitializeAsync()
    {
        theProducer = new EventHubProducerClient(Servers.AzureEventHubsConnectionString, "hub7");
        await theProducer.GetPartitionIdsAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _running.ToArray()) await stopAsync(host);
        NumberedHandler.Forget(theRun);
        await theProducer.DisposeAsync();
        await theCheckpoints.DeleteIfExistsAsync();
    }

    private async Task<IHost> startAsync(EndpointMode mode, string node = "one",
        Action<AzureEventHubListenerConfiguration>? listen = null, Action<WolverineOptions>? configure = null)
    {
        var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.ServiceName = node;
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.DrainTimeout = 5.Seconds();
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(NumberedHandler));
            opts.Services.AddResourceSetupOnStartup();

            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString)
                .CheckpointToBlobStorage(theCheckpoints)
                .ConfigureProcessor(x =>
                {
                    x.LoadBalancingUpdateInterval = 1.Seconds();
                    x.PartitionOwnershipExpirationInterval = 5.Seconds();
                });

            var listener = opts.ListenToAzureEventHub("hub7").DefaultIncomingMessage<Numbered>();
            switch (mode)
            {
                case EndpointMode.Inline:
                    listener.ProcessInline();
                    break;
                case EndpointMode.BufferedInMemory:
                    listener.BufferedInMemory();
                    break;
                default:
                    opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "eventhubs");
                    listener.UseDurableInbox();
                    break;
            }

            listen?.Invoke(listener);
            configure?.Invoke(opts);
        }).StartAsync(TestContext.Current.CancellationToken);

        _running.Add(host);
        return host;
    }

    // As another application would send them: JSON, and no Wolverine metadata at all
    private async Task sendAsync(string partitionId, params int[] numbers)
    {
        using var batch = await theProducer.CreateBatchAsync(new CreateBatchOptions { PartitionId = partitionId });
        foreach (var number in numbers)
        {
            batch.TryAdd(new EventData(JsonSerializer.SerializeToUtf8Bytes(new Numbered(theRun, number)))).ShouldBeTrue();
        }

        await theProducer.SendAsync(batch, TestContext.Current.CancellationToken);
    }

    // A partition gets its first checkpoint when a node takes it, which is shortly after that node has started
    private async Task<EventPosition> checkpointAsync(string partitionId)
    {
        var store = new BlobCheckpointStore(theCheckpoints);
        EventProcessorCheckpoint? checkpoint = null;
        for (var i = 0; i < 300 && checkpoint == null; i++)
        {
            if (i > 0) await Task.Delay(100, TestContext.Current.CancellationToken);
            checkpoint = await store.GetCheckpointAsync(theProducer.FullyQualifiedNamespace, "hub7", "$Default",
                partitionId, TestContext.Current.CancellationToken);
        }

        return checkpoint.ShouldNotBeNull().StartingPosition;
    }

    private async Task stopAsync(IHost host)
    {
        _running.Remove(host);
        await host.StopAsync();
        host.Dispose();
    }

    [Theory]
    [InlineData(EndpointMode.Inline)]
    [InlineData(EndpointMode.BufferedInMemory)]
    [InlineData(EndpointMode.Durable)]
    public async Task a_restart_loses_nothing_and_repeats_nothing(EndpointMode mode)
    {
        var first = await startAsync(mode);

        // At once, since a listener that began at the SDK's idea of the latest event could miss these. And only in one
        // partition: the others have no progress of their own to come back to
        await sendAsync("0", 1, 2, 3);
        await NumberedHandler.WaitForAsync(theRun, 1, 2, 3);
        await stopAsync(first);

        await sendAsync("0", 4);
        await sendAsync("1", 5);

        var second = await startAsync(mode);
        await sendAsync("2", 6);
        await NumberedHandler.WaitForAsync(theRun, 4, 5, 6);
        await stopAsync(second);

        NumberedHandler.Handled(theRun).Order().ShouldBe([1, 2, 3, 4, 5, 6]);
    }

    [Theory]
    [InlineData(EndpointMode.Inline)]
    [InlineData(EndpointMode.BufferedInMemory)]
    public async Task what_was_unfinished_at_a_stop_is_handled_after_the_restart(EndpointMode mode)
    {
        NumberedHandler.Hold(theRun, 2);
        var first = await startAsync(mode, listen: x =>
        {
            if (mode != EndpointMode.Inline) x.Sequential();
        }, configure: x => x.Durability.DrainTimeout = 1.Seconds());

        var beginning = await checkpointAsync("0");
        await sendAsync("0", 1, 2, 3);
        await NumberedHandler.WaitUntilHeldAsync(theRun, 2);
        await stopAsync(first);

        // Saved by the time the host has stopped, although the handler outlived the drain
        (await checkpointAsync("0")).ShouldNotBe(beginning);

        // 1 finished before the stop, so it is behind the checkpoint. 2 did not, so neither 2 nor 3 is
        NumberedHandler.Handled(theRun).ShouldBe([1]);
        NumberedHandler.StopHolding(theRun);

        var second = await startAsync(mode);
        await NumberedHandler.WaitForAsync(theRun, 2, 3);
        await stopAsync(second);

        NumberedHandler.Handled(theRun).Count(x => x == 1).ShouldBe(1);
    }

    // The listening agent waits one drain timeout for the disposal, and the process may exit right after that
    [Fact]
    public async Task a_handler_that_outlives_the_stop_does_not_hold_up_the_final_checkpoint()
    {
        await theCheckpoints.CreateAsync(cancellationToken: TestContext.Current.CancellationToken);
        await using var transport = new AzureEventHubsTransport
        {
            ConnectionString = Servers.AzureEventHubsConnectionString,
            CheckpointStore = new BlobCheckpointStore(theCheckpoints)
        };

        var hub = transport.Hubs["hub7"];
        hub.Mode = EndpointMode.Inline;
        hub.CheckpointInterval = 1.Hours();

        // Finishes the first event, and never returns from the second
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var never = new TaskCompletionSource();
        var count = 0;
        var receiver = Substitute.For<IReceiver>();
        receiver.ReceivedAsync(Arg.Any<IListener>(), Arg.Any<Envelope>()).Returns(call =>
        {
            if (Interlocked.Increment(ref count) == 1) return call.Arg<IListener>().CompleteAsync(call.Arg<Envelope>());
            held.TrySetResult();
            return new ValueTask(never.Task);
        });

        var listener = new EventHubListener(hub, new EventHubEnvelopeMapper(hub), receiver, NullLogger.Instance, 4.Seconds());
        await listener.StartAsync(TestContext.Current.CancellationToken);
        var beginning = await checkpointAsync("0");
        await sendAsync("0", 1, 2);
        await held.Task.WaitAsync(45.Seconds(), TestContext.Current.CancellationToken);

        await listener.StopAsync();
        var stopwatch = Stopwatch.StartNew();
        await listener.DisposeAsync();
        stopwatch.Elapsed.ShouldBeLessThan(3.Seconds());
        (await checkpointAsync("0")).ShouldNotBe(beginning);

        never.SetResult();
    }

    [Fact]
    public async Task the_inbox_recognizes_an_event_that_is_read_again()
    {
        var first = await startAsync(EndpointMode.Durable);
        await sendAsync("0", 1, 2);
        await NumberedHandler.WaitForAsync(theRun, 1, 2);
        await stopAsync(first);

        // Without its checkpoints, the listener reads the same events again
        await theCheckpoints.DeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
        var second = await startAsync(EndpointMode.Durable, listen: x => x.BeginAt(theStart).Sequential());
        await sendAsync("0", 3);
        await NumberedHandler.WaitForAsync(theRun, 3);
        await stopAsync(second);

        NumberedHandler.Handled(theRun).Order().ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task without_an_inbox_an_event_that_is_read_again_is_handled_again()
    {
        // Shows that the test above really does read its events twice
        var first = await startAsync(EndpointMode.BufferedInMemory);
        await sendAsync("0", 1);
        await NumberedHandler.WaitForAsync(theRun, 1);
        await stopAsync(first);

        await theCheckpoints.DeleteAsync(cancellationToken: TestContext.Current.CancellationToken);
        var second = await startAsync(EndpointMode.BufferedInMemory, listen: x => x.BeginAt(theStart).Sequential());
        await sendAsync("0", 2);
        await NumberedHandler.WaitForAsync(theRun, 2);
        await stopAsync(second);

        NumberedHandler.Handled(theRun).ShouldBe([1, 1, 2]);
    }

    [Fact]
    public async Task beginning_at_the_earliest_event_reads_what_is_already_there()
    {
        await sendAsync("3", 1, 2);

        var host = await startAsync(EndpointMode.Inline, listen: x => x.BeginAtEarliest());
        await NumberedHandler.WaitForAsync(theRun, 1, 2);
        await stopAsync(host);
    }

    [Fact]
    public async Task an_inline_listener_keeps_each_partition_in_order()
    {
        var host = await startAsync(EndpointMode.Inline);
        await Task.WhenAll(Enumerable.Range(0, 4)
            .Select(p => sendAsync(p.ToString(), Enumerable.Range(p * 100, 50).ToArray())));

        await NumberedHandler.WaitForAsync(theRun, Enumerable.Range(0, 4).SelectMany(p => Enumerable.Range(p * 100, 50)).ToArray());
        await stopAsync(host);

        foreach (var partition in NumberedHandler.Handled(theRun).GroupBy(x => x / 100))
        {
            partition.ShouldBe(Enumerable.Range(partition.Key * 100, 50));
        }
    }

    [Fact]
    public async Task two_nodes_share_the_partitions_and_one_takes_over_from_the_other()
    {
        var one = await startAsync(EndpointMode.BufferedInMemory, "one");
        await sendAsync("0", 1);
        await NumberedHandler.WaitForAsync(theRun, 1);

        var two = await startAsync(EndpointMode.BufferedInMemory, "two");

        // Until both nodes have had a share. Every number has to turn up, moved partition or not
        var next = 2;
        for (var i = 0; i < 60 && NumberedHandler.Nodes(theRun).Count < 2; i++)
        {
            for (var partition = 0; partition < 4; partition++) await sendAsync(partition.ToString(), next++);
            await Task.Delay(250, TestContext.Current.CancellationToken);
        }

        NumberedHandler.Nodes(theRun).Order().ShouldBe(["one", "two"]);

        await stopAsync(one);
        for (var partition = 0; partition < 4; partition++) await sendAsync(partition.ToString(), next++);

        await NumberedHandler.WaitForAsync(theRun, Enumerable.Range(1, next - 1).ToArray());
        await stopAsync(two);
    }

    [Fact]
    public async Task back_pressure_pauses_the_listener_without_giving_up_its_partitions()
    {
        var host = await startAsync(EndpointMode.BufferedInMemory);
        var agent = host.GetRuntime().Endpoints.FindListeningAgent(AzureEventHubsEndpointUri.Hub("hub7"))
            .ShouldBeOfType<ListeningAgent>();
        var listener = agent.Listener.ShouldBeOfType<EventHubListener>();
        IPausesForBackPressure pausable = listener;
        pausable.PausesForBackPressure.ShouldBeTrue();

        await sendAsync("0", 1);
        await NumberedHandler.WaitForAsync(theRun, 1);

        await pausable.PauseForBackPressureAsync();
        var progress = listener.Checkpointer.ProgressFor("0").ShouldNotBeNull();
        await sendAsync("0", 2, 3);

        // Longer than the ownership expiry, so this also shows that a paused listener keeps renewing it
        (await SpecAssert.ContinuallyAsync(() => NumberedHandler.Handled(theRun).SequenceEqual(new[] { 1 }), 7.Seconds(),
                interval: 250.Milliseconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("NumberedHandler.Handled(theRun) stays [1] for 7.Seconds()");
        listener.Checkpointer.ProgressFor("0").ShouldBeSameAs(progress);

        await pausable.ResumeAfterBackPressureAsync();
        await NumberedHandler.WaitForAsync(theRun, 2, 3);
        await stopAsync(host);
        NumberedHandler.Handled(theRun).Order().ShouldBe([1, 2, 3]);
    }

    [Fact]
    public async Task an_unreadable_event_does_not_hold_up_its_partition()
    {
        var first = await startAsync(EndpointMode.BufferedInMemory,
            listen: x => x.UseInterop(new FailingMapper()));

        await sendAsync("0", 1, FailingMapper.Unreadable, 3);
        await NumberedHandler.WaitForAsync(theRun, 1, 3);
        await stopAsync(first);

        // Finished, not merely skipped: the checkpoint is past it
        var second = await startAsync(EndpointMode.BufferedInMemory);
        await sendAsync("0", 4);
        await NumberedHandler.WaitForAsync(theRun, 4);
        await stopAsync(second);

        NumberedHandler.Handled(theRun).Order().ShouldBe([1, 3, 4]);
    }

    [Fact]
    public async Task a_missing_container_or_hub_says_what_to_check()
    {
        async Task<Exception> failureAsync(string hubName)
        {
            await using var transport = new AzureEventHubsTransport
            {
                ConnectionString = Servers.AzureEventHubsConnectionString,
                CheckpointStore = new BlobCheckpointStore(theCheckpoints)
            };

            var listener = new EventHubListener(transport.Hubs[hubName], new EventHubEnvelopeMapper(transport.Hubs[hubName]),
                Substitute.For<IReceiver>(), NullLogger.Instance, 5.Seconds());
            var ex = await Should.ThrowAsync<InvalidOperationException>(() => listener.StartAsync(CancellationToken.None));
            await listener.DisposeAsync();
            return ex;
        }

        // Nothing has created the container yet
        var noContainer = await failureAsync("hub7");
        noContainer.Message.ShouldContain("'hub7'");
        noContainer.Message.ShouldContain("checkpoint container");
        noContainer.InnerException.ShouldBeOfType<Azure.RequestFailedException>();

        await theCheckpoints.CreateAsync(cancellationToken: TestContext.Current.CancellationToken);
        var noHub = await failureAsync("no-such-hub");
        noHub.Message.ShouldContain("'no-such-hub'");
        noHub.Message.ShouldContain("Check that the hub");
    }

    private class FailingMapper : IEventHubEnvelopeMapper
    {
        public const int Unreadable = 666;

        public void MapEnvelopeToOutgoing(Envelope envelope, EventData outgoing) => throw new NotSupportedException();

        public void MapIncomingToEnvelope(Envelope envelope, EventData incoming)
        {
            if (incoming.EventBody.ToString().Contains(Unreadable.ToString())) throw new FormatException("unreadable");
            envelope.Data = incoming.EventBody.ToArray();
        }
    }
}

public record Numbered(string Run, int Number);

public static class NumberedHandler
{
    private static readonly object _lock = new();
    private static readonly List<(string Run, int Number, string Node)> _handled = [];
    private static readonly Dictionary<(string Run, int Number), TaskCompletionSource> _held = [];

    public static async Task Handle(Numbered message, WolverineOptions options, CancellationToken token)
    {
        TaskCompletionSource? held;
        lock (_lock) _held.TryGetValue((message.Run, message.Number), out held);
        if (held != null)
        {
            // Never finishes on this node, as if the process had died in the middle of it
            held.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
        }

        lock (_lock) _handled.Add((message.Run, message.Number, options.ServiceName!));
    }

    public static IReadOnlyList<int> Handled(string run)
    {
        lock (_lock) return _handled.Where(x => x.Run == run).Select(x => x.Number).ToArray();
    }

    public static IReadOnlyList<string> Nodes(string run)
    {
        lock (_lock) return _handled.Where(x => x.Run == run).Select(x => x.Node).Distinct().ToArray();
    }

    public static async Task WaitForAsync(string run, params int[] numbers)
    {
        // The emulator now and then takes about 14 seconds to replay old events
        var deadline = DateTime.UtcNow.AddSeconds(45);
        while (numbers.Except(Handled(run)).Any())
        {
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException(
                    $"Never handled {string.Join(", ", numbers.Except(Handled(run)))}. Handled {string.Join(", ", Handled(run))}");
            }

            await Task.Delay(25);
        }
    }

    public static void Hold(string run, int number)
    {
        lock (_lock) _held[(run, number)] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static Task WaitUntilHeldAsync(string run, int number)
    {
        lock (_lock) return _held[(run, number)].Task.WaitAsync(30.Seconds());
    }

    public static void StopHolding(string run)
    {
        lock (_lock)
        {
            foreach (var key in _held.Keys.Where(x => x.Run == run).ToArray()) _held.Remove(key);
        }
    }

    public static void Forget(string run)
    {
        StopHolding(run);
        lock (_lock) _handled.RemoveAll(x => x.Run == run);
    }
}
