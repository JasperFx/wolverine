using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Runtime.WorkerQueues;

public record BatchedItem7118(string Name);

public class BatchedItem7118Handler
{
    public static readonly ConcurrentBag<string> Handled = new();
    public static TaskCompletionSource? Gate;

    public async Task Handle(BatchedItem7118[] items)
    {
        if (Gate != null) await Gate.Task;
        foreach (var item in items) Handled.Add(item.Name);
    }
}

/// <summary>
/// GH-7118. A batch member's delivery is acknowledged when the member enters its batch, not when the batch has been
/// handled. So the members that are waiting are lost in a crash, and none of them counts towards the broker's own limit.
/// Decided this way on purpose: the durable inbox is there for messages that must not be lost.
/// </summary>
public class batch_members_settlement_per_mode_7118 : IAsyncLifetime
{
    private IHost _host = null!;
    private WolverineRuntime theRuntime = null!;

    public async ValueTask InitializeAsync()
    {
        BatchedItem7118Handler.Handled.Clear();
        BatchedItem7118Handler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BatchedItem7118Handler>();
                opts.BatchMessagesOf<BatchedItem7118>(x =>
                {
                    x.BatchSize = 5;
                    x.TriggerTime = 100.Milliseconds();
                });
            })
            .StartAsync(TestContext.Current.CancellationToken);

        theRuntime = (WolverineRuntime)_host.Services.GetRequiredService<IWolverineRuntime>();
    }

    public async ValueTask DisposeAsync()
    {
        BatchedItem7118Handler.Gate?.TrySetResult();
        BatchedItem7118Handler.Gate = null;
        await _host.StopAsync();
        _host.Dispose();
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task members_are_acknowledged_when_they_enter_their_batch(EndpointMode mode)
    {
        var endpoint = new NativeAckStubEndpoint("native-ack", new StubTransport()) { Mode = mode };
        endpoint.Compile(theRuntime);
        var pipeline = new HandlerPipeline(theRuntime, theRuntime, endpoint);

        IReceiver receiver = mode == EndpointMode.NativeAck
            ? new NativeAckReceiver(endpoint, theRuntime, pipeline)
            : new InlineReceiver(endpoint, theRuntime, pipeline);

        var listener = new RecordingListener();
        for (var i = 0; i < 5; i++)
        {
            await receiver.ReceivedAsync(listener, new Envelope(new BatchedItem7118("item" + i))
            {
                MessageType = typeof(BatchedItem7118).ToMessageTypeName()
            });
        }

        await waitUntil(() => theRuntime.BatchingPendingCounts.PendingFor(listener.Address) == 5);

        await waitUntil(() => listener.Completed.Count == 5);

        BatchedItem7118Handler.Handled.ShouldBeEmpty();
        theRuntime.BatchingPendingCounts.PendingFor(listener.Address).ShouldBe(5);
        await waitUntil(() => ((IHasQueueDepth)receiver).QueueCount == 0);
        listener.Deferred.ShouldBeEmpty();
    }

    [Theory]
    [InlineData(EndpointMode.NativeAck)]
    [InlineData(EndpointMode.Inline)]
    public async Task no_more_members_wait_in_batches_than_the_listener_may_hold(EndpointMode mode)
    {
        var endpoint = new NativeAckStubEndpoint("native-ack", new StubTransport())
        {
            Mode = mode, BufferingLimits = new BufferingLimits(10, 5)
        };
        endpoint.Compile(theRuntime);
        var pipeline = new HandlerPipeline(theRuntime, theRuntime, endpoint);

        IReceiver receiver = mode == EndpointMode.NativeAck
            ? new NativeAckReceiver(endpoint, theRuntime, pipeline)
            : new InlineReceiver(endpoint, theRuntime, pipeline);

        var listener = new RecordingListener();
        for (var i = 0; i < 40; i++)
        {
            var envelope = new Envelope(new BatchedItem7118("item" + i))
            {
                MessageType = typeof(BatchedItem7118).ToMessageTypeName()
            };
            _ = Task.Run(async () => await receiver.ReceivedAsync(listener, envelope),
                TestContext.Current.CancellationToken);
        }

        await waitUntil(() => theRuntime.BatchingPendingCounts.PendingFor(listener.Address) >= 10);
        await Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);

        theRuntime.BatchingPendingCounts.PendingFor(listener.Address).ShouldBe(10);

        // The others are still the broker's
        listener.Completed.Count.ShouldBe(10);

        BatchedItem7118Handler.Gate!.SetResult();
        await waitUntil(() => BatchedItem7118Handler.Handled.Count == 40);
        await waitUntil(() => listener.Completed.Count == 40);
    }

    private static async Task waitUntil(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException();
            await Task.Delay(25);
        }
    }
}
