using System.Collections.Concurrent;
using System.Diagnostics;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AzureServiceBus.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests;

public record AsbLimitedWork(int Number);

public class AsbLimitedWorkHandler
{
    public static readonly ConcurrentBag<int> Handled = new();
    public static TaskCompletionSource? Gate;

    public static async Task Handle(AsbLimitedWork message)
    {
        if (Gate is { } gate) await gate.Task;
        Handled.Add(message.Number);
    }
}

/// <summary>
/// GH-7118. A prefetch count is a limit on the messages an Azure Service Bus receiver holds, so a native ack listener
/// with one needs no other. With prefetch switched off nothing limits it, and its BufferingLimits apply.
/// </summary>
public class native_ack_back_pressure_7118 : IAsyncLifetime
{
    public ValueTask InitializeAsync()
    {
        AsbLimitedWorkHandler.Handled.Clear();
        AsbLimitedWorkHandler.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        AsbLimitedWorkHandler.Gate?.TrySetResult();
        AsbLimitedWorkHandler.Gate = null;
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(null, false)] // two per lane by default
    [InlineData(50, false)]
    [InlineData(0, true)]
    public void buffering_limits_apply_when_prefetch_is_off(int? prefetchCount, bool enforced)
    {
        var endpoint = new AzureServiceBusQueue(new AzureServiceBusTransport(), "limits-7118")
        {
            Mode = EndpointMode.NativeAck
        };
        if (prefetchCount.HasValue) endpoint.PrefetchCount = prefetchCount.Value;

        endpoint.ShouldEnforceBackPressure().ShouldBe(enforced);
        endpoint.InFlightLimit.HasValue.ShouldBe(!enforced);
    }

    /// <summary>
    /// What the rule above rests on, asked of the client library itself: it takes in no more messages than its prefetch
    /// count until messages it handed out are settled, however often it is asked. It makes room for several at a time, so
    /// settling a single message need not be enough
    /// </summary>
    [Fact]
    public async Task the_client_receives_no_more_than_its_prefetch_count_until_some_are_settled()
    {
        var queueName = "prefetch-7118-" + Guid.NewGuid().ToString("N")[..8];
        var management = new ServiceBusAdministrationClient(Servers.AzureServiceBusManagementConnectionString);
        await management.CreateQueueAsync(queueName, TestContext.Current.CancellationToken);

        try
        {
            await using var client = new ServiceBusClient(Servers.AzureServiceBusConnectionString);
            await using var sender = client.CreateSender(queueName);
            for (var i = 0; i < 20; i++)
            {
                await sender.SendMessageAsync(new ServiceBusMessage("m" + i), TestContext.Current.CancellationToken);
            }

            await using var receiver = client.CreateReceiver(queueName,
                new ServiceBusReceiverOptions { PrefetchCount = 5 });

            var held = new List<ServiceBusReceivedMessage>();
            for (var i = 0; i < 5; i++)
            {
                // One at a time: a receive that asks for more than the prefetch count adds to the credit
                held.AddRange(await receiver.ReceiveMessagesAsync(1, 5.Seconds(), TestContext.Current.CancellationToken));
            }

            held.Count.ShouldBe(5);
            (await receiver.ReceiveMessagesAsync(1, 3.Seconds(), TestContext.Current.CancellationToken))
                .ShouldBeEmpty();

            foreach (var message in held)
            {
                await receiver.CompleteMessageAsync(message, TestContext.Current.CancellationToken);
            }

            (await receiver.ReceiveMessagesAsync(1, 5.Seconds(), TestContext.Current.CancellationToken))
                .Count.ShouldBe(1);
        }
        finally
        {
            await management.DeleteQueueAsync(queueName, CancellationToken.None);
        }
    }

    [Fact]
    public async Task a_listener_over_its_limit_stops_receiving_and_carries_on_once_its_backlog_is_handled()
    {
        var queueName = "native-ack-7118-" + Guid.NewGuid().ToString("N")[..8];

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAzureServiceBusTesting();
                opts.ListenToAzureServiceBusQueue(queueName)
                    .BufferedInMemory(new BufferingLimits(20, 10))
                    .ProcessInParallelWithNativeAcks()
                    .PrefetchCount(0)
                    .MaximumParallelMessages(5);

                opts.Discovery.DisableConventionalDiscovery().IncludeType<AsbLimitedWorkHandler>();
                opts.Durability.DrainTimeout = 2.Seconds();
                opts.PublishMessage<AsbLimitedWork>().ToAzureServiceBusQueue(queueName);
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = (WolverineRuntime)host.Services.GetRequiredService<IWolverineRuntime>();
        var agent = runtime.Endpoints.ActiveListeners().OfType<ListeningAgent>()
            .Single(x => x.Endpoint.Mode == EndpointMode.NativeAck);
        var listener = agent.Listener.ShouldNotBeNull();

        var bus = host.MessageBus();
        for (var i = 0; i < 60; i++) await bus.SendAsync(new AsbLimitedWork(i));

        // The handlers are blocked, so everything the listener takes in stays with it
        await waitUntil(() => agent.Status == ListeningStatus.TooBusy, 30.Seconds());

        // A receive that was under way when the listener was paused may still bring in one more batch
        await Task.Delay(runtimeWaitTime(agent), TestContext.Current.CancellationToken);
        var held = agent.QueueCount;
        held.ShouldBeGreaterThan(20);

        for (var i = 60; i < 100; i++) await bus.SendAsync(new AsbLimitedWork(i));
        await Task.Delay(4.Seconds(), TestContext.Current.CancellationToken);

        agent.Status.ShouldBe(ListeningStatus.TooBusy);
        agent.QueueCount.ShouldBe(held);

        // Paused, not stopped: the listener that received the messages is the one that has to settle them
        agent.Listener.ShouldBeSameAs(listener);

        AsbLimitedWorkHandler.Gate!.SetResult();
        await waitUntil(() => AsbLimitedWorkHandler.Handled.Distinct().Count() == 100, 60.Seconds());

        agent.Listener.ShouldBeSameAs(listener);
        agent.Status.ShouldBe(ListeningStatus.Accepting);

        // The pause handed nothing back to the broker
        AsbLimitedWorkHandler.Handled.Count.ShouldBe(100);

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    private static TimeSpan runtimeWaitTime(ListeningAgent agent)
        => ((AzureServiceBusEndpoint)agent.Endpoint).MaximumWaitTime + 1.Seconds();

    private static async Task waitUntil(Func<bool> condition, TimeSpan timeout)
    {
        var watch = Stopwatch.StartNew();
        while (!condition())
        {
            if (watch.Elapsed > timeout) throw new TimeoutException();
            await Task.Delay(50);
        }
    }
}
