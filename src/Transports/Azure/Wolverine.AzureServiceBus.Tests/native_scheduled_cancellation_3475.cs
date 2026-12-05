#pragma warning disable xUnit1051
using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AzureServiceBus.Internal;
using Wolverine.Runtime;
using Wolverine.Runtime.Scheduled;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests;

/// <summary>
/// GH-3475 (spike). With EnableNativeScheduledCancellation(), a message Azure Service Bus schedules natively is
/// scheduled through ScheduleMessageAsync, the sequence number is kept, and IMessageBus.CancelScheduledAsync() cancels
/// it in Azure Service Bus. Against the emulator
/// </summary>
public class native_scheduled_cancellation_3475 : IAsyncLifetime
{
    private IHost _host = null!;

    public ValueTask InitializeAsync()
    {
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync();
    }

    private async Task<IHost> startAsync(bool enableCancellation, bool inline)
    {
        _host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            var asb = opts.UseAzureServiceBusTesting().AutoProvision().AutoPurgeOnStartup();
            if (enableCancellation) asb.EnableNativeScheduledCancellation();

            opts.ListenToAzureServiceBusQueue("cancel3475");

            var subscriber = opts.PublishMessage<AsbScheduledReminder>().ToAzureServiceBusQueue("cancel3475");
            if (inline) subscriber.SendInline();

            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(AsbScheduledReminderHandler));
        }).StartAsync();

        return _host;
    }

    private static async Task waitUntilBrokerHasItAsync(IHost host, Guid envelopeId)
    {
        var registry = ((WolverineRuntime)host.GetRuntime()).NativeScheduled;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (registry.TryFind(envelopeId, out var message) && message.NativeHandle != null) return;
            await Task.Delay(100);
        }

        throw new TimeoutException("The scheduled message was never sent to Azure Service Bus");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task cancel_a_message_azure_service_bus_scheduled(bool inline)
    {
        var host = await startAsync(enableCancellation: true, inline);
        var bookingId = Guid.NewGuid().ToString();

        var scheduled = await host.MessageBus().ScheduleWithCancellationAsync(new AsbScheduledReminder(bookingId),
            5.Seconds(), new DeliveryOptions { GroupId = $"booking/{bookingId}" });
        await waitUntilBrokerHasItAsync(host, scheduled.EnvelopeIds.Single());

        // Azure Service Bus holds it as a scheduled message under the sequence number Wolverine kept
        await using var client =
            new Azure.Messaging.ServiceBus.ServiceBusClient(IntegrationTests.Servers.AzureServiceBusConnectionString);
        var before = await client.CreateReceiver("cancel3475").PeekMessagesAsync(50);
        before.ShouldContain(x => x.State == Azure.Messaging.ServiceBus.ServiceBusMessageState.Scheduled);

        var result = await host.MessageBus().CancelScheduledGroupAsync($"booking/{bookingId}");
        result.Cancelled.ShouldBe(1);
        result.NotCancellable.ShouldBe(0);

        // Gone from the queue. The 2.0.1 emulator still delivers a cancelled scheduled message when its time comes
        // (see native_scheduled_cancellation_raw_sdk_probe_3475), so non-delivery can only be proven on Azure itself
        var after = await client.CreateReceiver("cancel3475").PeekMessagesAsync(50);
        after.ShouldNotContain(x => x.State == Azure.Messaging.ServiceBus.ServiceBusMessageState.Scheduled);

        // Cancelled, so it is forgotten, and asking again by id is too late
        (await scheduled.CancelAsync()).TooLate.ShouldBe(1);
    }

    [Fact]
    public async Task without_opting_in_it_is_not_cancellable()
    {
        var host = await startAsync(enableCancellation: false, inline: false);
        var bookingId = Guid.NewGuid().ToString();

        await host.MessageBus().ScheduleAsync(new AsbScheduledReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        var result = await host.MessageBus().CancelScheduledGroupAsync($"booking/{bookingId}");
        result.Cancelled.ShouldBe(0);
        result.NotCancellable.ShouldBe(1);
    }

    [Fact]
    public async Task a_sequence_number_azure_service_bus_no_longer_has_is_too_late()
    {
        var host = await startAsync(enableCancellation: true, inline: true);

        // Make sure the queue exists
        await host.MessageBus().ScheduleAsync(new AsbScheduledReminder(Guid.NewGuid().ToString()), 1.Hours());

        var runtime = host.GetRuntime();
        var agent = runtime.Endpoints.GetOrBuildSendingAgent(
            runtime.Options.AzureServiceBusTransport().Queues["cancel3475"].Uri);
        var canceller = NativeScheduledCancellation.FindFor(agent).ShouldBeOfType<InlineAzureServiceBusSender>();

        var bogus = new NativeScheduledMessage(Guid.NewGuid(), agent.Destination, DateTimeOffset.UtcNow.AddHours(1))
        {
            NativeHandle = 999_999_999L
        };

        (await canceller.TryCancelScheduledAsync(bogus, CancellationToken.None)).ShouldBeFalse();
    }
}

public class native_scheduled_cancellation_raw_sdk_probe_3475 : IAsyncLifetime
{
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync();

    // GH-3475 (spike). The Azure Service Bus emulator (2.0.1) takes a cancelled scheduled message off the queue, but
    // still delivers it, under a new sequence number, when its time comes. Azure itself does not. This pins the
    // emulator's behaviour with the raw SDK, without Wolverine in the way, so the day it is fixed this goes red
    [Fact]
    public async Task the_emulator_still_delivers_a_cancelled_scheduled_message()
    {
        using var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.UseAzureServiceBusTesting().AutoProvision().AutoPurgeOnStartup();
            opts.PublishMessage<AsbScheduledReminder>().ToAzureServiceBusQueue("rawprobe3475");
        }).StartAsync();

        await using var client =
            new Azure.Messaging.ServiceBus.ServiceBusClient(IntegrationTests.Servers.AzureServiceBusConnectionString);
        var sender = client.CreateSender("rawprobe3475");

        var seq = await sender.ScheduleMessageAsync(new Azure.Messaging.ServiceBus.ServiceBusMessage("hello"),
            DateTimeOffset.UtcNow.AddSeconds(5));
        Console.WriteLine($"SPIKE>>> raw sequence number {seq}");

        var peeked = await client.CreateReceiver("rawprobe3475").PeekMessagesAsync(10);
        Console.WriteLine(
            $"SPIKE>>> peeked before cancel: {string.Join(",", peeked.Select(x => $"{x.SequenceNumber}:{x.State}"))}");

        await sender.CancelScheduledMessageAsync(seq);

        peeked = await client.CreateReceiver("rawprobe3475").PeekMessagesAsync(10);
        Console.WriteLine(
            $"SPIKE>>> peeked after cancel: {string.Join(",", peeked.Select(x => $"{x.SequenceNumber}:{x.State}"))}");

        await Task.Delay(8000);
        var received = await client.CreateReceiver("rawprobe3475").ReceiveMessageAsync(TimeSpan.FromSeconds(3));
        Console.WriteLine(
            $"SPIKE>>> received after the scheduled time: {(received == null ? "nothing" : $"{received.SequenceNumber} body '{received.Body}' enqueued {received.EnqueuedTime:O} at {DateTimeOffset.UtcNow:O}")}");

        peeked.ShouldBeEmpty();
        received.ShouldNotBeNull();
        received.Body.ToString().ShouldBe("hello");
    }
}

public record AsbScheduledReminder(string BookingId);

public static class AsbScheduledReminderHandler
{
    public static readonly ConcurrentDictionary<string, DateTimeOffset> Received = new();

    public static void Handle(AsbScheduledReminder reminder)
    {
        Received[reminder.BookingId] = DateTimeOffset.UtcNow;
    }
}
