#pragma warning disable xUnit1051
using System.Collections.Concurrent;
using Azure.Messaging.ServiceBus;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AzureServiceBus.Internal;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Runtime.Scheduled;
using Wolverine.Tracking;
using Wolverine.Transports.Sending;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests;

/// <summary>
/// GH-3475. With EnableNativeScheduledCancellation(), a message Azure Service Bus schedules natively is scheduled
/// through ScheduleMessageAsync, the sequence number is kept, and the bus cancels and reschedules it in Azure Service
/// Bus. No message store here, so the sequence number lives in this process only. Against the emulator, which honours
/// the cancel (the message leaves the queue) but, in 2.0.1, still delivers a cancelled scheduled message when its time
/// comes (see native_scheduled_cancellation_emulator_limitation_3475). These tests assert what the emulator honours
/// </summary>
public class native_scheduled_cancellation_3475 : IAsyncLifetime
{
    public const string QueueName = "cancel3475";
    private IHost _host = null!;

    public ValueTask InitializeAsync()
    {
        AsbScheduledReminderHandler.Received.Clear();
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

    private async Task<IHost> startAsync(bool enableCancellation, bool inline, bool optOut = false)
    {
        _host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            var asb = opts.UseAzureServiceBusTesting().AutoProvision().AutoPurgeOnStartup();
            if (enableCancellation) asb.EnableNativeScheduledCancellation();

            opts.ListenToAzureServiceBusQueue(QueueName);

            var subscriber = opts.PublishMessage<AsbScheduledReminder>().ToAzureServiceBusQueue(QueueName);
            if (inline) subscriber.SendInline();
            if (optOut) subscriber.DisableNativeScheduledCancellation();

            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(AsbScheduledReminderHandler));
        }).StartAsync();

        return _host;
    }

    internal static async Task<NativeScheduledMessage> waitUntilBrokerHasItAsync(IHost host, Guid envelopeId)
    {
        var registry = ((WolverineRuntime)host.GetRuntime()).NativeScheduled;
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (registry.TryFind(envelopeId, out var message) && message.NativeHandle != null) return message;
            await Task.Delay(100);
        }

        throw new TimeoutException("The scheduled message was never sent to Azure Service Bus");
    }

    internal static async Task<IReadOnlyList<ServiceBusReceivedMessage>> scheduledInAsync(string connectionString,
        string queueName)
    {
        await using var client = new ServiceBusClient(connectionString);
        var receiver = client.CreateReceiver(queueName);
        var peeked = await receiver.PeekMessagesAsync(50);
        return peeked.Where(x => x.State == ServiceBusMessageState.Scheduled).ToList();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task cancel_a_message_azure_service_bus_scheduled(bool inline)
    {
        var host = await startAsync(enableCancellation: true, inline);
        var bookingId = Guid.NewGuid().ToString();

        var scheduled = await host.MessageBus().ScheduleWithCancellationAsync(new AsbScheduledReminder(bookingId),
            1.Hours(), new DeliveryOptions { GroupId = $"booking/{bookingId}" });
        var remembered = await waitUntilBrokerHasItAsync(host, scheduled.EnvelopeIds.Single());

        // Azure Service Bus holds it as a scheduled message under the sequence number Wolverine kept
        var before = await scheduledInAsync(Servers.AzureServiceBusConnectionString, QueueName);
        before.Single().SequenceNumber.ShouldBe((long)remembered.NativeHandle!);

        var result = await host.MessageBus().CancelScheduledGroupAsync($"booking/{bookingId}");
        result.Cancelled.ShouldBe(1);
        result.NotCancellable.ShouldBe(0);

        // Gone from the queue. Whether it is still delivered at its time can only be proven on Azure itself
        (await scheduledInAsync(Servers.AzureServiceBusConnectionString, QueueName)).ShouldBeEmpty();

        // Cancelled, so it is forgotten, and asking again by id is too late
        (await scheduled.CancelAsync()).TooLate.ShouldBe(1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task reschedule_a_message_azure_service_bus_scheduled(bool inline)
    {
        var host = await startAsync(enableCancellation: true, inline);
        var bookingId = Guid.NewGuid().ToString();

        var scheduled = await host.MessageBus().ScheduleWithCancellationAsync(new AsbScheduledReminder(bookingId),
            1.Hours(), new DeliveryOptions { GroupId = $"booking/{bookingId}" });
        var original = await waitUntilBrokerHasItAsync(host, scheduled.EnvelopeIds.Single());

        var later = DateTimeOffset.UtcNow.AddHours(2);
        var result = await scheduled.RescheduleAsync(later);
        result.Rescheduled.ShouldBe(1);
        result.NotCancellable.ShouldBe(0);

        // One scheduled message left: the copy, at the new time, under a new sequence number and a MessageId of its
        // own (duplicate detection would drop a repeat of the original's), carrying the envelope id beside it
        var copy = (await scheduledInAsync(Servers.AzureServiceBusConnectionString, QueueName)).Single();
        copy.SequenceNumber.ShouldNotBe((long)original.NativeHandle!);
        copy.ScheduledEnqueueTime.ShouldBe(later, 2.Seconds());
        copy.MessageId.ShouldNotBe(scheduled.EnvelopeIds.Single().ToString());
        copy.ApplicationProperties[AzureServiceBusRequeue.EnvelopeIdKey].ShouldBe(scheduled.EnvelopeIds.Single().ToString());

        // Remembered under the new sequence number, so a later cancel reaches the copy
        ((WolverineRuntime)host.GetRuntime()).NativeScheduled.TryFind(scheduled.EnvelopeIds.Single(), out var moved)
            .ShouldBeTrue();
        moved.NativeHandle.ShouldBe(copy.SequenceNumber);

        (await scheduled.CancelAsync()).Cancelled.ShouldBe(1);
        (await scheduledInAsync(Servers.AzureServiceBusConnectionString, QueueName)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_rescheduled_message_is_delivered_at_the_new_time_as_the_same_envelope()
    {
        var host = await startAsync(enableCancellation: true, inline: true);
        var bookingId = Guid.NewGuid().ToString();

        var scheduled = await host.MessageBus().ScheduleWithCancellationAsync(new AsbScheduledReminder(bookingId),
            1.Hours());
        await waitUntilBrokerHasItAsync(host, scheduled.EnvelopeIds.Single());

        (await scheduled.RescheduleAsync(DateTimeOffset.UtcNow.AddSeconds(2))).Rescheduled.ShouldBe(1);

        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (!AsbScheduledReminderHandler.Received.ContainsKey(bookingId) && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(250);
        }

        // The receiving side reads the envelope id from beside the copy's own MessageId
        AsbScheduledReminderHandler.Received[bookingId].EnvelopeId.ShouldBe(scheduled.EnvelopeIds.Single());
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
    public async Task an_endpoint_left_out_is_not_cancellable()
    {
        var host = await startAsync(enableCancellation: true, inline: false, optOut: true);
        var bookingId = Guid.NewGuid().ToString();

        await host.MessageBus().ScheduleAsync(new AsbScheduledReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        // Wait for the batch to go out, then it is still in Azure Service Bus, but Wolverine has no handle on it
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while ((await scheduledInAsync(Servers.AzureServiceBusConnectionString, QueueName)).Count == 0 &&
               DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(250);
        }

        var result = await host.MessageBus().CancelScheduledGroupAsync($"booking/{bookingId}");
        result.Cancelled.ShouldBe(0);
        result.NotCancellable.ShouldBe(1);
        (await scheduledInAsync(Servers.AzureServiceBusConnectionString, QueueName)).Count.ShouldBe(1);
    }

    [Theory]
    [InlineData(999_999_999L)]
    [InlineData("999999999")]
    public async Task a_sequence_number_azure_service_bus_no_longer_has_is_too_late(object handle)
    {
        var host = await startAsync(enableCancellation: true, inline: true);

        // Make sure the queue exists
        await host.MessageBus().ScheduleAsync(new AsbScheduledReminder(Guid.NewGuid().ToString()), 1.Hours());

        var runtime = host.GetRuntime();
        var agent = runtime.Endpoints.GetOrBuildSendingAgent(
            runtime.Options.AzureServiceBusTransport().Queues[QueueName].Uri);
        var canceller = NativeScheduledCancellation.FindFor(agent).ShouldBeOfType<InlineAzureServiceBusSender>();

        // As the sequence number comes back from Azure Service Bus, or from the message store
        var bogus = new NativeScheduledMessage(Guid.NewGuid(), agent.Destination, DateTimeOffset.UtcNow.AddHours(1))
        {
            NativeHandle = handle
        };

        (await canceller.TryCancelScheduledAsync(bogus, CancellationToken.None)).ShouldBeFalse();
    }

    [Fact]
    public async Task rescheduling_one_azure_service_bus_no_longer_has_is_too_late_and_leaves_no_copy()
    {
        var host = await startAsync(enableCancellation: true, inline: true);
        var bookingId = Guid.NewGuid().ToString();

        var scheduled = await host.MessageBus().ScheduleWithCancellationAsync(new AsbScheduledReminder(bookingId),
            1.Hours());
        var remembered = await waitUntilBrokerHasItAsync(host, scheduled.EnvelopeIds.Single());
        var real = (long)remembered.NativeHandle!;

        // A sequence number Azure Service Bus no longer has, as for a message it already delivered. (Cancelling the
        // real one behind Wolverine's back doesn't do: the 2.0.1 emulator keeps a cancelled scheduled message and
        // accepts a second cancel of it, which is the same bug that makes it deliver cancelled messages)
        remembered.NativeHandle = 999_999_999L;

        var result = await scheduled.RescheduleAsync(DateTimeOffset.UtcNow.AddHours(2));
        result.Rescheduled.ShouldBe(0);
        result.TooLate.ShouldBe(1);

        // The copy scheduled for the new time was taken back again, so only the untouched original is left
        (await scheduledInAsync(Servers.AzureServiceBusConnectionString, QueueName)).Single().SequenceNumber
            .ShouldBe(real);
    }
}

/// <summary>
/// GH-3475. With a relational message store, the sequence number is kept in the main store's wolverine_native_scheduled
/// table, so a node that never saw the message, or the same node after a restart, can cancel or reschedule it
/// </summary>
public class native_scheduled_cancellation_across_nodes_3475 : IAsyncLifetime
{
    private const string QueueName = "cancel3475nodes";
    private const string SchemaName = "native3475_asb";
    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        // A clean table, before either node starts
        var first = await startNodeAsync(durableOutbox: false);
        await first.ResetResourceState();
        await first.StopAsync();
        first.Dispose();
        _hosts.Remove(first);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }

        await AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync();
    }

    private async Task<IHost> startNodeAsync(bool durableOutbox)
    {
        var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

            opts.UseAzureServiceBusTesting().AutoProvision().EnableNativeScheduledCancellation();

            var subscriber = opts.PublishMessage<AsbScheduledReminder>().ToAzureServiceBusQueue(QueueName);
            if (durableOutbox) subscriber.UseDurableOutbox();

            opts.Discovery.DisableConventionalDiscovery();
        }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private static async Task<NativeScheduledMessage> keptAsync(IHost host, Guid envelopeId)
    {
        var store = host.GetRuntime().Storage.NativeScheduledMessages;
        store.Enabled.ShouldBeTrue();

        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var found = await store.FindNativeScheduledAsync(
                new ScheduledMessageQuery { MessageIds = [envelopeId] }, CancellationToken.None);
            if (found.Count == 1) return found[0];

            await Task.Delay(100);
        }

        throw new TimeoutException("The sequence number was never kept in the message store");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task another_node_cancels_it(bool durableOutbox)
    {
        var scheduling = await startNodeAsync(durableOutbox);
        var other = await startNodeAsync(durableOutbox);
        var bookingId = Guid.NewGuid().ToString();

        var scheduled = await scheduling.MessageBus().ScheduleWithCancellationAsync(
            new AsbScheduledReminder(bookingId), 1.Hours(), new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        var kept = await keptAsync(scheduling, scheduled.EnvelopeIds.Single());
        var inQueue = (await native_scheduled_cancellation_3475.scheduledInAsync(Servers.AzureServiceBusConnectionString,
            QueueName)).Single();
        kept.NativeHandle.ShouldBe(inQueue.SequenceNumber.ToString());

        // The other node never saw it
        var result = await other.MessageBus().CancelScheduledGroupAsync($"booking/{bookingId}");
        result.Cancelled.ShouldBe(1);
        result.NotCancellable.ShouldBe(0);

        (await native_scheduled_cancellation_3475.scheduledInAsync(Servers.AzureServiceBusConnectionString, QueueName))
            .ShouldBeEmpty();

        (await other.GetRuntime().Storage.NativeScheduledMessages.FindNativeScheduledAsync(
            new ScheduledMessageQuery { MessageIds = [scheduled.EnvelopeIds.Single()] }, CancellationToken.None))
            .ShouldBeEmpty();

        // The node that scheduled it still remembers the sequence number and asks Azure Service Bus again. Azure answers
        // MessageNotFound, which is TooLate. The 2.0.1 emulator keeps a cancelled scheduled message and accepts the
        // second cancel, so here it may come back Cancelled; either way it is not reported as not cancellable
        var again = await scheduled.CancelAsync();
        (again.TooLate + again.Cancelled).ShouldBe(1);
        again.NotCancellable.ShouldBe(0);
    }

    [Fact]
    public async Task the_same_node_cancels_it_after_a_restart()
    {
        var before = await startNodeAsync(durableOutbox: false);
        var scheduled = await before.MessageBus().ScheduleWithCancellationAsync(
            new AsbScheduledReminder(Guid.NewGuid().ToString()), 1.Hours());
        await keptAsync(before, scheduled.EnvelopeIds.Single());

        await before.StopAsync();
        before.Dispose();
        _hosts.Remove(before);

        var after = await startNodeAsync(durableOutbox: false);
        var result = await after.MessageBus().CancelScheduledAsync(
            new ScheduledMessageQuery { MessageIds = [scheduled.EnvelopeIds.Single()] });

        result.Cancelled.ShouldBe(1);
        (await native_scheduled_cancellation_3475.scheduledInAsync(Servers.AzureServiceBusConnectionString, QueueName))
            .ShouldBeEmpty();
    }

    [Fact]
    public async Task another_node_reschedules_it_and_the_first_node_cancels_the_copy()
    {
        var scheduling = await startNodeAsync(durableOutbox: false);
        var other = await startNodeAsync(durableOutbox: false);
        var bookingId = Guid.NewGuid().ToString();

        var scheduled = await scheduling.MessageBus().ScheduleWithCancellationAsync(
            new AsbScheduledReminder(bookingId), 1.Hours(), new DeliveryOptions { GroupId = $"booking/{bookingId}" });
        var original = await keptAsync(scheduling, scheduled.EnvelopeIds.Single());

        var later = DateTimeOffset.UtcNow.AddHours(3);
        var result = await other.MessageBus().RescheduleScheduledAsync(
            new ScheduledMessageQuery { GroupId = $"booking/{bookingId}" }, later);
        result.Rescheduled.ShouldBe(1);

        var copy = (await native_scheduled_cancellation_3475.scheduledInAsync(Servers.AzureServiceBusConnectionString,
            QueueName)).Single();
        copy.ScheduledEnqueueTime.ShouldBe(later, 2.Seconds());

        var moved = await keptAsync(other, scheduled.EnvelopeIds.Single());
        moved.NativeHandle.ShouldBe(copy.SequenceNumber.ToString());
        moved.NativeHandle.ShouldNotBe(original.NativeHandle);
        moved.ScheduledTime.ShouldBe(later, 1.Seconds());

        // The first node remembers the old sequence number, but the store's is the one it cancels by
        (await scheduled.CancelAsync()).Cancelled.ShouldBe(1);
        (await native_scheduled_cancellation_3475.scheduledInAsync(Servers.AzureServiceBusConnectionString, QueueName))
            .ShouldBeEmpty();
    }
}

/// <summary>
/// GH-3475. A tenant added with AddTenantByConnectionString() has its own namespace (asb-emulator-2 here), and a
/// message scheduled for that tenant is cancelled in that namespace, also by a node that only finds the sequence number
/// in the message store and has to find the tenant's sender from the tenant id kept beside it
/// </summary>
// Isolated, like strict_tenancy_5196: it uses asb-emulator-2 as a tenant namespace
[Trait("Isolated", "true")]
public class native_scheduled_cancellation_tenants_3475 : IAsyncLifetime
{
    private const string Tenant = "tenantB";
    private const string QueueName = "cancel3475tenants";
    private const string SchemaName = "native3475_tenants";
    private readonly List<IHost> _hosts = [];

    public async ValueTask InitializeAsync()
    {
        await AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync(Servers.AzureServiceBusTenantManagementConnectionString);

        var first = await startNodeAsync();
        await first.ResetResourceState();
        await first.StopAsync();
        first.Dispose();
        _hosts.Remove(first);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
        {
            await host.StopAsync();
            host.Dispose();
        }

        await AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync();
        await AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync(Servers.AzureServiceBusTenantManagementConnectionString);
    }

    private async Task<IHost> startNodeAsync()
    {
        var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.ServiceName = "native3475tenants";
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

            opts.UseAzureServiceBusTesting()
                .AutoProvision()
                .AddTenantByConnectionString(Tenant, Servers.AzureServiceBusTenantConnectionString)
                .EnableNativeScheduledCancellation();

            // The tenant's emulator takes administration on its own management port
            opts.AzureServiceBusTransport().Tenants[Tenant].Transport.ManagementConnectionString =
                Servers.AzureServiceBusTenantManagementConnectionString;

            opts.PublishMessage<AsbScheduledReminder>().ToAzureServiceBusQueue(QueueName);

            // Listening is what provisions the queue in the tenant's namespace too
            opts.ListenToAzureServiceBusQueue(QueueName);

            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(AsbScheduledReminderHandler));
            opts.Policies.DisableConventionalLocalRouting();
        }).StartAsync();

        _hosts.Add(host);
        return host;
    }

    private static async Task waitUntilScheduledAsync(string connectionString, int count)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if ((await native_scheduled_cancellation_3475.scheduledInAsync(connectionString, QueueName)).Count == count)
            {
                return;
            }

            await Task.Delay(100);
        }

        throw new TimeoutException($"Expected {count} scheduled message(s) in {connectionString}");
    }

    [Fact]
    public async Task a_message_scheduled_in_the_tenants_namespace_is_cancelled_there()
    {
        var host = await startNodeAsync();
        var bookingId = Guid.NewGuid().ToString();

        var scheduled = await host.MessageBus().ScheduleWithCancellationAsync(new AsbScheduledReminder(bookingId),
            1.Hours(), new DeliveryOptions { TenantId = Tenant, GroupId = $"booking/{bookingId}" });

        // And one with no tenant, in the broker's own namespace, that the tenant's cancel must leave alone
        await host.MessageBus().ScheduleAsync(new AsbScheduledReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        await waitUntilScheduledAsync(Servers.AzureServiceBusTenantConnectionString, 1);
        await waitUntilScheduledAsync(Servers.AzureServiceBusConnectionString, 1);

        (await scheduled.CancelAsync()).Cancelled.ShouldBe(1);

        (await native_scheduled_cancellation_3475.scheduledInAsync(Servers.AzureServiceBusTenantConnectionString,
            QueueName)).ShouldBeEmpty();
        (await native_scheduled_cancellation_3475.scheduledInAsync(Servers.AzureServiceBusConnectionString,
            QueueName)).Count.ShouldBe(1);
    }

    [Fact]
    public async Task another_node_cancels_a_tenants_message_in_the_tenants_namespace()
    {
        var scheduling = await startNodeAsync();
        var other = await startNodeAsync();
        var bookingId = Guid.NewGuid().ToString();

        await scheduling.MessageBus().ScheduleAsync(new AsbScheduledReminder(bookingId), 1.Hours(),
            new DeliveryOptions { TenantId = Tenant, GroupId = $"booking/{bookingId}" });
        await waitUntilScheduledAsync(Servers.AzureServiceBusTenantConnectionString, 1);

        // The other node only has the message store's row: the queue's destination and the tenant id
        var result = await other.MessageBus().CancelScheduledAsync(new ScheduledMessageQuery
        {
            GroupId = $"booking/{bookingId}", TenantId = Tenant
        });

        result.Cancelled.ShouldBe(1);
        (await native_scheduled_cancellation_3475.scheduledInAsync(Servers.AzureServiceBusTenantConnectionString,
            QueueName)).ShouldBeEmpty();
    }
}

/// <summary>
/// GH-3475. EMULATOR LIMITATION, not a Wolverine test. The Azure Service Bus emulator (2.0.1) takes a cancelled
/// scheduled message off the queue, but still delivers it, under a new sequence number, when its time comes. Azure
/// itself does not. This pins the emulator's behaviour with the raw SDK, without Wolverine in the way, so that the day
/// a newer emulator fixes it the Wolverine tests above can also assert non-delivery. Explicit, so it only runs when
/// asked for (<c>--explicit only</c>): it proves nothing about Wolverine and waits on the emulator's clock.
/// Non-delivery of a cancelled message has to be checked against a real Azure Service Bus namespace
/// </summary>
public class native_scheduled_cancellation_emulator_limitation_3475 : IAsyncLifetime
{
    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync();

    [Fact(Explicit = true)]
    public async Task the_emulator_still_delivers_a_cancelled_scheduled_message()
    {
        using var host = await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.UseAzureServiceBusTesting().AutoProvision().AutoPurgeOnStartup();
            opts.PublishMessage<AsbScheduledReminder>().ToAzureServiceBusQueue("rawprobe3475");
        }).StartAsync();

        await using var client = new ServiceBusClient(Servers.AzureServiceBusConnectionString);
        var sender = client.CreateSender("rawprobe3475");

        var seq = await sender.ScheduleMessageAsync(new ServiceBusMessage("hello"),
            DateTimeOffset.UtcNow.AddSeconds(5));

        await sender.CancelScheduledMessageAsync(seq);

        var peeked = await client.CreateReceiver("rawprobe3475").PeekMessagesAsync(10);
        peeked.ShouldBeEmpty();

        await Task.Delay(8000);
        var received = await client.CreateReceiver("rawprobe3475").ReceiveMessageAsync(TimeSpan.FromSeconds(3));

        // Azure itself would deliver nothing here
        received.ShouldNotBeNull();
        received.Body.ToString().ShouldBe("hello");
    }
}

public record AsbScheduledReminder(string BookingId);

public static class AsbScheduledReminderHandler
{
    public static readonly ConcurrentDictionary<string, (Guid EnvelopeId, DateTimeOffset ReceivedAt)> Received = new();

    public static void Handle(AsbScheduledReminder reminder, Envelope envelope)
    {
        Received[reminder.BookingId] = (envelope.Id, DateTimeOffset.UtcNow);
    }
}
