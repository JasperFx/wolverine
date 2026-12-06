using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
/// GH-6187 / GH-5602. Cancelling and rescheduling database-scheduled messages through the message bus, for every
/// message store. A store's suite subclasses this and supplies its persistence. Each message goes either to a durable
/// local queue or to a TCP endpoint without native scheduling, which Wolverine wraps and keeps in its own store until
/// it is due. The scheduled message poller never runs here, so what is due is decided only by the application's clock
/// </summary>
public abstract class ScheduledMessageCancellationCompliance : IAsyncLifetime
{
    protected IHost theHost = null!;
    protected readonly ShiftableClock theClock = new();

    /// <summary>Wire this provider's message persistence into the options</summary>
    protected abstract void configureStorage(WolverineOptions opts);

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(CancellationComplianceHandler));

                configureStorage(opts);
                opts.Durability.Mode = DurabilityMode.Solo;

                // Nothing here may be released by the scheduled message poller
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 1.Hours();

                opts.Policies.UseDurableLocalQueues();
                opts.PublishMessage<CancellationComplianceNotice>().ToPort(PortFinder.GetAvailablePort());

                opts.Services.AddSingleton<TimeProvider>(theClock);
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await theHost.ResetResourceState();
    }

    public virtual async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private IScheduledMessages storeScheduledMessages => theHost.GetRuntime().Storage.ScheduledMessages;

    private async Task<int> countInStoreAsync(string groupId)
    {
        var results = await storeScheduledMessages.QueryAsync(new ScheduledMessageQuery { GroupId = groupId },
            CancellationToken.None);
        return results.TotalCount;
    }

    private async Task scheduleBothAsync(IMessageBus bus, string bookingId, string groupId)
    {
        // One for a durable local queue, one wrapped for an endpoint without native scheduling
        await bus.ScheduleAsync(new CancellationComplianceReminder(bookingId), DateTimeOffset.UtcNow.AddHours(1),
            new DeliveryOptions { GroupId = groupId });
        await bus.ScheduleAsync(new CancellationComplianceNotice(bookingId), DateTimeOffset.UtcNow.AddHours(2),
            new DeliveryOptions { GroupId = groupId });
    }

    [Fact]
    public async Task cancel_by_group_id()
    {
        var bus = theHost.MessageBus();
        await scheduleBothAsync(bus, "1", "booking/1");
        await scheduleBothAsync(bus, "2", "booking/2");

        var result = await bus.CancelScheduledGroupAsync("booking/1");

        result.Cancelled.ShouldBe(2);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);

        (await countInStoreAsync("booking/1")).ShouldBe(0);
        (await countInStoreAsync("booking/2")).ShouldBe(2);
    }

    [Fact]
    public async Task reschedule_by_group_id()
    {
        var bus = theHost.MessageBus();
        await scheduleBothAsync(bus, "1", "booking/1");
        await scheduleBothAsync(bus, "2", "booking/2");

        var newTime = DateTimeOffset.UtcNow.AddDays(3);
        var result = await bus.RescheduleScheduledGroupAsync("booking/1", newTime);

        result.Rescheduled.ShouldBe(2);
        result.TooLate.ShouldBe(0);

        var booking1 = await storeScheduledMessages.QueryAsync(new ScheduledMessageQuery { GroupId = "booking/1" },
            CancellationToken.None);
        booking1.Messages.ShouldAllBe(x => x.ScheduledTime!.Value > DateTimeOffset.UtcNow.AddDays(2));

        var booking2 = await storeScheduledMessages.QueryAsync(new ScheduledMessageQuery { GroupId = "booking/2" },
            CancellationToken.None);
        booking2.Messages.ShouldAllBe(x => x.ScheduledTime!.Value < DateTimeOffset.UtcNow.AddDays(2));
    }

    [Fact]
    public async Task cancel_by_the_envelope_id_of_a_message_held_in_the_store()
    {
        var bus = theHost.MessageBus();

        var local = await bus.ScheduleWithCancellationAsync(new CancellationComplianceReminder("1"),
            DateTimeOffset.UtcNow.AddHours(1));

        // Held as a wrapper in the store, and still found by the real message's id
        var wrapped = await bus.ScheduleWithCancellationAsync(new CancellationComplianceNotice("1"),
            DateTimeOffset.UtcNow.AddHours(1));

        (await local.CancelAsync()).Cancelled.ShouldBe(1);
        (await bus.CancelScheduledAsync(wrapped.EnvelopeIds.Single())).Cancelled.ShouldBe(1);

        // Gone now, so asking again is too late
        var again = await local.CancelAsync();
        again.Cancelled.ShouldBe(0);
        again.TooLate.ShouldBe(1);
    }

    [Fact]
    public async Task reschedule_by_envelope_id()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new CancellationComplianceNotice("1"),
            DateTimeOffset.UtcNow.AddHours(1), new DeliveryOptions { GroupId = "booking/1" });

        var result = await scheduled.RescheduleAsync(DateTimeOffset.UtcNow.AddDays(3));
        result.Rescheduled.ShouldBe(1);

        var found = await storeScheduledMessages.QueryAsync(new ScheduledMessageQuery { GroupId = "booking/1" },
            CancellationToken.None);
        found.Messages.Single().ScheduledTime!.Value.ShouldBeGreaterThan(DateTimeOffset.UtcNow.AddDays(2));
    }

    [Fact]
    public async Task a_message_already_due_is_too_late()
    {
        var bus = theHost.MessageBus();
        await scheduleBothAsync(bus, "1", "booking/1");

        // Both are due now by the application's clock, so the scheduler may already be running them
        theClock.Advance(3.Hours());

        var cancelled = await bus.CancelScheduledGroupAsync("booking/1");
        cancelled.Cancelled.ShouldBe(0);
        cancelled.TooLate.ShouldBe(2);

        var rescheduled = await bus.RescheduleScheduledGroupAsync("booking/1", DateTimeOffset.UtcNow.AddDays(3));
        rescheduled.Rescheduled.ShouldBe(0);
        rescheduled.TooLate.ShouldBe(2);

        // Left alone, for the scheduler to run
        (await countInStoreAsync("booking/1")).ShouldBe(2);
    }

    [Fact]
    public async Task the_bus_tenant_scopes_what_it_cancels()
    {
        var tenantA = theHost.MessageBus();
        tenantA.TenantId = "a";
        await scheduleBothAsync(tenantA, "1", "booking/1");

        var tenantB = theHost.MessageBus();
        tenantB.TenantId = "b";
        await scheduleBothAsync(tenantB, "1", "booking/1");

        (await tenantA.CancelScheduledGroupAsync("booking/1")).Cancelled.ShouldBe(2);

        // Tenant b's are untouched
        var remaining = await storeScheduledMessages.QueryAsync(new ScheduledMessageQuery { GroupId = "booking/1" },
            CancellationToken.None);
        remaining.TotalCount.ShouldBe(2);
        remaining.Messages.ShouldAllBe(x => x.TenantId == "b");
    }

    [Fact]
    public async Task the_store_reports_what_it_changed()
    {
        var bus = theHost.MessageBus();
        await scheduleBothAsync(bus, "1", "booking/1");

        var now = DateTimeOffset.UtcNow;
        var result = await storeScheduledMessages.TryCancelAsync(new ScheduledMessageQuery { GroupId = "booking/1" },
            now, CancellationToken.None);

        result.Cancelled.ShouldBe(2);
        result.TooLate.ShouldBe(0);
    }

    // GH-6191. A message held as a wrapper for an endpoint without native scheduling is stored with the wrapper's
    // message type, "scheduled-envelope". Scheduled message management finds and reports it by its real one
    private static readonly string NoticeType = typeof(CancellationComplianceNotice).ToMessageTypeName();
    private static readonly string ReminderType = typeof(CancellationComplianceReminder).ToMessageTypeName();

    [Fact]
    public async Task query_by_message_type_finds_a_message_held_as_a_wrapper()
    {
        var bus = theHost.MessageBus();
        await scheduleBothAsync(bus, "1", "booking/1");

        var notices = await storeScheduledMessages.QueryAsync(new ScheduledMessageQuery { MessageType = NoticeType },
            CancellationToken.None);

        notices.TotalCount.ShouldBe(1);
        notices.Messages.Single().MessageType.ShouldBe(NoticeType);

        var all = await storeScheduledMessages.QueryAsync(new ScheduledMessageQuery { GroupId = "booking/1" },
            CancellationToken.None);
        all.Messages.Select(x => x.MessageType).OrderBy(x => x).ShouldBe(new[] { NoticeType, ReminderType }.Order());
    }

    [Fact]
    public async Task summary_counts_a_message_held_as_a_wrapper_by_its_real_type()
    {
        var bus = theHost.MessageBus();
        await scheduleBothAsync(bus, "1", "booking/1");
        await scheduleBothAsync(bus, "2", "booking/2");

        var counts = await storeScheduledMessages.SummarizeAsync("compliance", CancellationToken.None);

        counts.ShouldNotContain(x => x.MessageType == Wolverine.Transports.TransportConstants.ScheduledEnvelope);
        counts.Single(x => x.MessageType == NoticeType).Count.ShouldBe(2);
        counts.Single(x => x.MessageType == ReminderType).Count.ShouldBe(2);
    }

    [Fact]
    public async Task cancel_by_message_type_cancels_a_message_held_as_a_wrapper()
    {
        var bus = theHost.MessageBus();
        await scheduleBothAsync(bus, "1", "booking/1");

        await storeScheduledMessages.CancelAsync(new ScheduledMessageQuery { MessageType = NoticeType },
            CancellationToken.None);

        var remaining = await storeScheduledMessages.QueryAsync(new ScheduledMessageQuery { GroupId = "booking/1" },
            CancellationToken.None);
        remaining.Messages.Select(x => x.MessageType).ShouldBe([ReminderType]);
    }

    [Fact]
    public async Task try_cancel_and_reschedule_by_message_type_change_a_message_held_as_a_wrapper()
    {
        var bus = theHost.MessageBus();
        await scheduleBothAsync(bus, "1", "booking/1");
        await scheduleBothAsync(bus, "2", "booking/2");

        var now = DateTimeOffset.UtcNow;
        var newTime = now.AddDays(3);

        var rescheduled = await storeScheduledMessages.TryRescheduleAsync(
            new ScheduledMessageQuery { MessageType = NoticeType, GroupId = "booking/1" }, newTime, now,
            CancellationToken.None);
        rescheduled.Rescheduled.ShouldBe(1);

        var notice = await storeScheduledMessages.QueryAsync(
            new ScheduledMessageQuery { MessageType = NoticeType, GroupId = "booking/1" }, CancellationToken.None);
        notice.Messages.Single().ScheduledTime!.Value.ShouldBeGreaterThan(now.AddDays(2));

        var cancelled = await storeScheduledMessages.TryCancelAsync(
            new ScheduledMessageQuery { MessageType = NoticeType }, now, CancellationToken.None);
        cancelled.Cancelled.ShouldBe(2);

        (await countInStoreAsync("booking/1")).ShouldBe(1);
        (await countInStoreAsync("booking/2")).ShouldBe(1);
    }
}

public record CancellationComplianceReminder(string BookingId);

public record CancellationComplianceNotice(string BookingId);

public static class CancellationComplianceHandler
{
    public static void Handle(CancellationComplianceReminder message)
    {
    }
}

/// <summary>
/// The application's clock for a test, moved forward by hand
/// </summary>
public class ShiftableClock : TimeProvider
{
    private TimeSpan _offset = TimeSpan.Zero;

    public void Advance(TimeSpan time) => _offset += time;

    public override DateTimeOffset GetUtcNow() => base.GetUtcNow().Add(_offset);
}
