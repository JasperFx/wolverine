using System.Diagnostics;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.ComplianceTests.DestinationIsolation;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
/// GH-6200. Cancelling and rescheduling scheduled messages that still wait, unsent, in the durable outbox, for every
/// message store. A store's suite subclasses this and supplies its persistence. Every message goes to a
/// <see cref="GatedTransport"/> destination standing in for a broker that schedules natively, so Wolverine keeps it in
/// the outbox until the sending agent hands it over. A destination that is down holds it there: the sending agent
/// breaks its circuit and keeps the message in memory and in its outbox row until the destination comes back. Neither
/// the scheduled message poller nor the outbox recovery runs here
/// </summary>
public abstract class OutboxScheduledMessageCancellationCompliance : IAsyncLifetime
{
    public const string DestinationName = "outbox-6200";

    private static readonly TimeSpan FailureBound = 15.Seconds();

    protected IHost theHost = null!;
    protected readonly ShiftableClock theClock = new();
    protected GatedEndpoint theDestination = null!;

    protected static Uri DestinationUri => GatedTransport.ToUri(DestinationName);

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Wire this provider's message persistence into the options</summary>
    protected abstract void configureStorage(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();

                configureStorage(opts);
                opts.Durability.Mode = DurabilityMode.Solo;

                // Neither the scheduled message poller nor the outbox recovery may run here
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 1.Hours();

                var transport = opts.Transports.GetOrCreate<GatedTransport>();
                theDestination = transport.Endpoints[DestinationName];
                theDestination.Mode = EndpointMode.Durable;
                theDestination.SupportsNativeScheduling = true;

                // Come back quickly once the destination is up again
                theDestination.PingIntervalForCircuitResume = 100.Milliseconds();

                opts.PublishMessage<OutboxReminder>().To(DestinationUri);
                opts.PublishMessage<OutboxNotice>().To(DestinationUri);

                opts.Services.AddSingleton<TimeProvider>(theClock);
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(Token);

        await resetStateAsync(theHost);
    }

    /// <summary>
    /// Start every scenario from empty storage. The default resets Wolverine's own resources
    /// </summary>
    protected virtual Task resetStateAsync(IHost host)
    {
        return host.ResetResourceState();
    }

    public virtual async ValueTask DisposeAsync()
    {
        // Nothing may still be waiting on the destination when the host stops
        theDestination.Unavailable = false;
        theDestination.SendGate.Open();

        await theHost.StopAsync();
        theHost.Dispose();
    }

    private DurableSendingAgent theSendingAgent =>
        (DurableSendingAgent)theHost.GetRuntime().Endpoints.GetOrBuildSendingAgent(DestinationUri);

    /// <summary>
    /// The outbox of the main message store
    /// </summary>
    protected IOutboxScheduledMessages theOutbox => (IOutboxScheduledMessages)theHost.GetRuntime().Storage;

    protected async Task<IReadOnlyList<Envelope>> outboxRowsAsync(string groupId)
    {
        var rows = await theOutbox.LoadOutgoingForScheduledChangesAsync(new ScheduledMessageQuery(), Token);
        return rows.Where(x => x.GroupId == groupId).ToList();
    }

    protected static DeliveryOptions inGroup(string groupId) => new() { GroupId = groupId };

    /// <summary>
    /// Wait until every one of these envelopes waits in the sending agent for the destination to come back
    /// </summary>
    protected async Task waitUntilHeldAsync(params Guid[] envelopeIds)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!envelopeIds.All(theSendingAgent.IsHeldForRetry))
        {
            if (stopwatch.Elapsed > FailureBound)
            {
                throw new TimeoutException("The sending agent never held the scheduled messages for retry");
            }

            await Task.Delay(25, Token);
        }
    }

    protected async Task waitUntilSentAsync(Guid envelopeId)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!theDestination.Sent.Contains(envelopeId))
        {
            if (stopwatch.Elapsed > FailureBound)
            {
                throw new TimeoutException($"Envelope {envelopeId} was never sent");
            }

            await Task.Delay(25, Token);
        }
    }

    /// <summary>
    /// Schedule while the destination is down, and wait until the sending agent holds the message in its outbox
    /// </summary>
    protected async Task<IScheduledMessage> scheduleWhileDownAsync(IMessageBus bus, object message,
        DateTimeOffset time, string groupId)
    {
        theDestination.Unavailable = true;
        var scheduled = await bus.ScheduleWithCancellationAsync(message, time, inGroup(groupId));
        await waitUntilHeldAsync(scheduled.EnvelopeIds.ToArray());
        return scheduled;
    }

    /// <summary>
    /// An outbox row written straight to the store, owned by <paramref name="ownerId"/>
    /// </summary>
    protected async Task<Envelope> storeOutboxRowAsync(int ownerId, string groupId)
    {
        var envelope = new Envelope(new OutboxReminder("stored"))
        {
            Destination = DestinationUri,
            ScheduledTime = DateTimeOffset.UtcNow.AddHours(1),
            GroupId = groupId,
            MessageType = typeof(OutboxReminder).ToMessageTypeName(),
            ContentType = "application/json",
            Data = "{\"BookingId\":\"stored\"}"u8.ToArray()
        };

        await theHost.GetRuntime().Storage.Outbox.StoreOutgoingAsync(envelope, ownerId);
        return envelope;
    }

    [Fact]
    public async Task cancel_by_envelope_id_while_the_message_waits_in_the_outbox()
    {
        var bus = theHost.MessageBus();
        var scheduled = await scheduleWhileDownAsync(bus, new OutboxReminder("1"), DateTimeOffset.UtcNow.AddHours(1),
            "booking/1");
        var control = await scheduleWhileDownAsync(bus, new OutboxReminder("2"), DateTimeOffset.UtcNow.AddHours(1),
            "booking/2");

        var result = await scheduled.CancelAsync();

        result.Cancelled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        (await outboxRowsAsync("booking/1")).ShouldBeEmpty();

        // Gone now, so asking again is too late
        (await scheduled.CancelAsync()).TooLate.ShouldBe(1);

        // The destination comes back, and only the message that was not cancelled is sent
        theDestination.Unavailable = false;
        await waitUntilSentAsync(control.EnvelopeIds.Single());
        theDestination.Sent.ShouldNotContain(scheduled.EnvelopeIds.Single());
    }

    [Fact]
    public async Task cancel_by_group_id_while_the_messages_wait_in_the_outbox()
    {
        var bus = theHost.MessageBus();
        await scheduleWhileDownAsync(bus, new OutboxReminder("1"), DateTimeOffset.UtcNow.AddHours(1), "booking/1");
        await scheduleWhileDownAsync(bus, new OutboxNotice("1"), DateTimeOffset.UtcNow.AddHours(2), "booking/1");
        var other = await scheduleWhileDownAsync(bus, new OutboxReminder("2"), DateTimeOffset.UtcNow.AddHours(1),
            "booking/2");

        var result = await bus.CancelScheduledGroupAsync("booking/1");

        result.Cancelled.ShouldBe(2);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        (await outboxRowsAsync("booking/1")).ShouldBeEmpty();
        (await outboxRowsAsync("booking/2")).Count.ShouldBe(1);

        theDestination.Unavailable = false;
        await waitUntilSentAsync(other.EnvelopeIds.Single());
        theDestination.Sent.Count.ShouldBe(1);
    }

    [Fact]
    public async Task cancel_by_query_while_the_messages_wait_in_the_outbox()
    {
        var bus = theHost.MessageBus();
        var soon = await scheduleWhileDownAsync(bus, new OutboxReminder("1"), DateTimeOffset.UtcNow.AddHours(1),
            "booking/1");
        await scheduleWhileDownAsync(bus, new OutboxReminder("1"), DateTimeOffset.UtcNow.AddHours(5), "booking/1");
        await scheduleWhileDownAsync(bus, new OutboxNotice("1"), DateTimeOffset.UtcNow.AddHours(1), "booking/1");

        // Only the reminder due within the next two hours
        var result = await bus.CancelScheduledAsync(new ScheduledMessageQuery
        {
            MessageType = typeof(OutboxReminder).ToMessageTypeName(),
            ExecutionTimeTo = DateTimeOffset.UtcNow.AddHours(2)
        });

        result.Cancelled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        var remaining = await outboxRowsAsync("booking/1");
        remaining.Count.ShouldBe(2);
        remaining.ShouldNotContain(x => x.Id == soon.EnvelopeIds.Single());
    }

    [Fact]
    public async Task reschedule_by_envelope_id_while_the_message_waits_in_the_outbox()
    {
        var bus = theHost.MessageBus();
        var scheduled = await scheduleWhileDownAsync(bus, new OutboxReminder("1"), DateTimeOffset.UtcNow.AddHours(1),
            "booking/1");

        var newTime = DateTimeOffset.UtcNow.AddDays(3);
        var result = await scheduled.RescheduleAsync(newTime);

        result.Rescheduled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        // The outbox row carries the new time
        var row = (await outboxRowsAsync("booking/1")).Single();
        row.ScheduledTime!.Value.ShouldBe(newTime, 1.Seconds());

        // And so does the message the broker finally gets
        theDestination.Unavailable = false;
        await waitUntilSentAsync(scheduled.EnvelopeIds.Single());
        theDestination.SentEnvelopes.Single().ScheduledTime!.Value.ShouldBe(newTime, 1.Seconds());
    }

    [Fact]
    public async Task reschedule_by_group_id_while_the_messages_wait_in_the_outbox()
    {
        var bus = theHost.MessageBus();
        await scheduleWhileDownAsync(bus, new OutboxReminder("1"), DateTimeOffset.UtcNow.AddHours(1), "booking/1");
        await scheduleWhileDownAsync(bus, new OutboxNotice("1"), DateTimeOffset.UtcNow.AddHours(2), "booking/1");

        var newTime = DateTimeOffset.UtcNow.AddDays(3);
        var result = await bus.RescheduleScheduledGroupAsync("booking/1", newTime);

        result.Rescheduled.ShouldBe(2);
        result.NotCancellable.ShouldBe(0);

        (await outboxRowsAsync("booking/1")).ShouldAllBe(x => x.ScheduledTime!.Value > DateTimeOffset.UtcNow.AddDays(2));
    }

    [Fact]
    public async Task a_message_being_sent_is_too_late()
    {
        // The destination takes the message, but does not finish sending it
        theDestination.SendGate.Close();

        // Not awaited yet: the send can hold up the call that schedules it
        var bus = theHost.MessageBus();
        var scheduling = bus.ScheduleWithCancellationAsync(new OutboxReminder("1"),
            DateTimeOffset.UtcNow.AddHours(1), inGroup("booking/1"));

        await theDestination.SendGate.FirstEntered.Task.WaitAsync(FailureBound, Token);

        var result = await theHost.MessageBus().CancelScheduledGroupAsync("booking/1");

        result.Cancelled.ShouldBe(0);
        result.TooLate.ShouldBe(1);
        result.NotCancellable.ShouldBe(0);

        // Left alone, so it is sent
        theDestination.SendGate.Open();
        var scheduled = await scheduling.AsTask().WaitAsync(FailureBound, Token);
        await waitUntilSentAsync(scheduled.EnvelopeIds.Single());
    }

    [Fact]
    public async Task a_message_already_due_is_too_late()
    {
        var bus = theHost.MessageBus();
        await scheduleWhileDownAsync(bus, new OutboxReminder("1"), DateTimeOffset.UtcNow.AddHours(1), "booking/1");

        theClock.Advance(2.Hours());

        var result = await bus.CancelScheduledGroupAsync("booking/1");
        result.Cancelled.ShouldBe(0);
        result.TooLate.ShouldBe(1);

        (await outboxRowsAsync("booking/1")).Count.ShouldBe(1);
    }

    [Fact]
    public async Task an_outbox_row_no_node_owns_is_cancelled()
    {
        var row = await storeOutboxRowAsync(TransportConstants.AnyNode, "booking/1");

        var result = await theHost.MessageBus().CancelScheduledGroupAsync("booking/1");

        result.Cancelled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
        (await outboxRowsAsync("booking/1")).ShouldNotContain(x => x.Id == row.Id);
    }

    [Fact]
    public async Task an_outbox_row_no_node_owns_is_rescheduled()
    {
        await storeOutboxRowAsync(TransportConstants.AnyNode, "booking/1");

        var newTime = DateTimeOffset.UtcNow.AddDays(3);
        var result = await theHost.MessageBus().RescheduleScheduledGroupAsync("booking/1", newTime);

        result.Rescheduled.ShouldBe(1);
        (await outboxRowsAsync("booking/1")).Single().ScheduledTime!.Value.ShouldBe(newTime, 1.Seconds());
    }

    [Fact]
    public async Task an_outbox_row_another_node_owns_is_too_late()
    {
        await storeOutboxRowAsync(999_999, "booking/1");

        var result = await theHost.MessageBus().CancelScheduledGroupAsync("booking/1");

        result.Cancelled.ShouldBe(0);
        result.TooLate.ShouldBe(1);
        (await outboxRowsAsync("booking/1")).Count.ShouldBe(1);
    }

    [Fact]
    public async Task the_outbox_recovery_never_sends_a_row_cancelled_after_it_read_it()
    {
        var cancelled = await storeOutboxRowAsync(TransportConstants.AnyNode, "booking/1");
        var rescheduled = await storeOutboxRowAsync(TransportConstants.AnyNode, "booking/2");

        // The recovery reads a page of unowned rows...
        var outbox = theHost.GetRuntime().Storage.Outbox;
        var read = await outbox.LoadOutgoingAsync(DestinationUri);
        read.Count.ShouldBe(2);

        // ...one is cancelled and one rescheduled before it claims them...
        (await theHost.MessageBus().CancelScheduledGroupAsync("booking/1")).Cancelled.ShouldBe(1);
        var newTime = DateTimeOffset.UtcNow.AddDays(3);
        (await theHost.MessageBus().RescheduleScheduledGroupAsync("booking/2", newTime)).Rescheduled.ShouldBe(1);

        // ...and it sends what it actually claimed, as it is now
        var node = theHost.GetRuntime().DurabilitySettings.AssignedNodeNumber;
        await outbox.DiscardAndReassignOutgoingAsync([], read.ToArray(), node);
        var claimed = await theOutbox.LoadClaimedOutgoingAsync(read.ToArray(), node);

        claimed.ShouldNotContain(x => x.Id == cancelled.Id);
        claimed.Single().Id.ShouldBe(rescheduled.Id);
        claimed.Single().ScheduledTime!.Value.ShouldBe(newTime, 1.Seconds());
    }

    [Fact]
    public async Task the_bus_tenant_scopes_what_it_cancels_in_the_outbox()
    {
        var tenantA = theHost.MessageBus();
        tenantA.TenantId = "a";
        await scheduleWhileDownAsync(tenantA, new OutboxReminder("1"), DateTimeOffset.UtcNow.AddHours(1), "booking/1");

        var tenantB = theHost.MessageBus();
        tenantB.TenantId = "b";
        await scheduleWhileDownAsync(tenantB, new OutboxReminder("1"), DateTimeOffset.UtcNow.AddHours(1), "booking/1");

        var result = await tenantA.CancelScheduledGroupAsync("booking/1");
        result.Cancelled.ShouldBe(1);
        result.NotCancellable.ShouldBe(0);

        // Tenant b's is untouched
        var remaining = await outboxRowsAsync("booking/1");
        remaining.Count.ShouldBe(1);
        remaining.Single().TenantId.ShouldBe("b");
    }
}

public record OutboxReminder(string BookingId);

public record OutboxNotice(string BookingId);
