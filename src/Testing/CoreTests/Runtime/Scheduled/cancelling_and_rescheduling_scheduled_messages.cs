using Bobcat;
// The samples read as application code, which has no test cancellation token
#pragma warning disable xUnit1051

using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Runtime.Scheduled;

/// <summary>
/// GH-6187. Cancelling and rescheduling scheduled messages through the message bus when there is no message store,
/// so scheduled messages live in Wolverine's in-memory scheduler, and when a broker schedules them natively
/// </summary>
public class cancelling_and_rescheduling_scheduled_messages : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(BookingReminderHandler))
                    .IncludeType(typeof(BookingCommandsHandler));

                // A broker that schedules natively: the stub transport stands in for one here
                opts.PublishMessage<PartnerNotice>().To("stub://partner");

                // The same broker, told to keep its scheduled messages in Wolverine
                opts.PublishMessage<PartnerAudit>().To("stub://audit").DisableNativeScheduledSend();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private static string newBooking() => Guid.NewGuid().ToString();

    #region sample_cancel_and_reschedule_scheduled_messages_from_the_bus

    [Fact]
    public async Task cancel_scheduled_messages_by_group_id()
    {
        var bookingId = newBooking();
        var bus = theHost.MessageBus();

        // Tag each scheduled message with the booking it belongs to
        await bus.ScheduleAsync(new BookingReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });
        await bus.ScheduleAsync(new BookingReminder(bookingId), 2.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        // Later, when the booking is cancelled
        var result = await bus.CancelScheduledGroupAsync($"booking/{bookingId}");

        result.Cancelled.ShouldBe(2);
        result.TooLate.ShouldBe(0);
        result.NotCancellable.ShouldBe(0);
    }

    [Fact]
    public async Task reschedule_scheduled_messages_by_group_id()
    {
        var bookingId = newBooking();
        var bus = theHost.MessageBus();

        await bus.ScheduleAsync(new BookingReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        // Move it, here to almost right away
        var result = await bus.RescheduleScheduledGroupAsync($"booking/{bookingId}",
            DateTimeOffset.UtcNow.AddMilliseconds(250));

        result.Rescheduled.ShouldBe(1);

        await BookingReminderHandler.WaitForAsync(bookingId);
    }

    [Fact]
    public async Task cancel_through_the_handle_from_schedule_with_cancellation()
    {
        var bus = theHost.MessageBus();

        var scheduled = await bus.ScheduleWithCancellationAsync(new BookingReminder(newBooking()), 1.Hours());

        var result = await scheduled.CancelAsync();
        result.Cancelled.ShouldBe(1);

        // It is gone now, so a second try is too late
        (await scheduled.CancelAsync()).TooLate.ShouldBe(1);
    }

    #endregion

    [Fact]
    public async Task cancel_by_envelope_id()
    {
        var bus = theHost.MessageBus();
        var scheduled = await bus.ScheduleWithCancellationAsync(new BookingReminder(newBooking()), 1.Hours());

        var result = await bus.CancelScheduledAsync(scheduled.EnvelopeIds.Single());

        result.Cancelled.ShouldBe(1);
        result.TooLate.ShouldBe(0);
    }

    [Fact]
    public async Task a_message_that_already_ran_is_too_late()
    {
        var bookingId = newBooking();
        var bus = theHost.MessageBus();

        var scheduled = await bus.ScheduleWithCancellationAsync(new BookingReminder(bookingId), 100.Milliseconds());
        await BookingReminderHandler.WaitForAsync(bookingId);

        var result = await scheduled.CancelAsync();

        result.Cancelled.ShouldBe(0);
        result.TooLate.ShouldBe(1);
    }

    [Fact]
    public async Task a_cancelled_message_never_runs()
    {
        var bookingId = newBooking();
        var bus = theHost.MessageBus();

        await bus.ScheduleAsync(new BookingReminder(bookingId), 300.Milliseconds(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        (await bus.CancelScheduledGroupAsync($"booking/{bookingId}")).Cancelled.ShouldBe(1);

        (await SpecAssert.ContinuallyAsync(() => !BookingReminderHandler.HasRun(bookingId), 1.Seconds())).ShouldBeTrue("BookingReminderHandler.HasRun(bookingId) stays false for 1.Seconds()");
    }

    [Fact]
    public async Task the_bus_tenant_scopes_what_it_cancels()
    {
        var bookingId = newBooking();

        var tenantA = theHost.MessageBus();
        tenantA.TenantId = "a";
        await tenantA.ScheduleAsync(new BookingReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        var tenantB = theHost.MessageBus();
        tenantB.TenantId = "b";
        (await tenantB.CancelScheduledGroupAsync($"booking/{bookingId}")).Cancelled.ShouldBe(0);

        (await tenantA.CancelScheduledGroupAsync($"booking/{bookingId}")).Cancelled.ShouldBe(1);
    }

    [Fact]
    public async Task without_a_message_store_the_store_api_works_on_the_in_memory_scheduler()
    {
        var bookingId = newBooking();
        var bus = theHost.MessageBus();
        await bus.ScheduleAsync(new BookingReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        var scheduledMessages = theHost.GetRuntime().Storage.ScheduledMessages;
        var query = new ScheduledMessageQuery { GroupId = $"booking/{bookingId}" };

        var found = await scheduledMessages.QueryAsync(query, CancellationToken.None);
        found.TotalCount.ShouldBe(1);
        found.Messages.Single().GroupId.ShouldBe($"booking/{bookingId}");

        // Before 7.0 this did nothing at all while the message still ran
        await scheduledMessages.CancelAsync(query, CancellationToken.None);

        (await scheduledMessages.QueryAsync(query, CancellationToken.None)).TotalCount.ShouldBe(0);
    }

    #region sample_natively_scheduled_messages_are_not_cancellable

    [Fact]
    public async Task a_message_scheduled_natively_in_a_broker_is_not_cancellable()
    {
        var bookingId = newBooking();
        var bus = theHost.MessageBus();

        // Routed to a broker endpoint that schedules natively
        await bus.ScheduleAsync(new PartnerNotice(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        var result = await bus.CancelScheduledGroupAsync($"booking/{bookingId}");

        // Wolverine says so instead of pretending
        result.Cancelled.ShouldBe(0);
        result.NotCancellable.ShouldBe(1);
    }

    [Fact]
    public async Task an_endpoint_that_disables_native_scheduling_keeps_its_messages_cancellable()
    {
        var bookingId = newBooking();
        var bus = theHost.MessageBus();

        // stub://audit is configured with DisableNativeScheduledSend()
        await bus.ScheduleAsync(new PartnerAudit(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        var result = await bus.CancelScheduledGroupAsync($"booking/{bookingId}");

        result.Cancelled.ShouldBe(1);
        result.NotCancellable.ShouldBe(0);
    }

    #endregion

    [Fact]
    public async Task rescheduling_a_natively_scheduled_message_is_not_possible_either()
    {
        var bookingId = newBooking();
        var bus = theHost.MessageBus();

        var scheduled = await bus.ScheduleWithCancellationAsync(new PartnerNotice(bookingId), 1.Hours());

        var result = await scheduled.RescheduleAsync(DateTimeOffset.UtcNow.AddHours(2));
        result.Rescheduled.ShouldBe(0);
        result.NotCancellable.ShouldBe(1);
        result.TooLate.ShouldBe(0);
    }

    [Fact]
    public async Task cancel_from_a_handler_side_effect()
    {
        var bookingId = newBooking();
        var bus = theHost.MessageBus();

        await bus.ScheduleAsync(new BookingReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        await bus.InvokeAsync(new CancelBooking(bookingId));

        (await bus.CancelScheduledGroupAsync($"booking/{bookingId}")).Cancelled.ShouldBe(0);
    }

    [Fact]
    public async Task reschedule_from_a_handler_side_effect()
    {
        var bookingId = newBooking();
        var bus = theHost.MessageBus();

        await bus.ScheduleAsync(new BookingReminder(bookingId), 1.Hours(),
            new DeliveryOptions { GroupId = $"booking/{bookingId}" });

        await bus.InvokeAsync(new MoveBooking(bookingId, DateTimeOffset.UtcNow.AddMilliseconds(250)));

        await BookingReminderHandler.WaitForAsync(bookingId);
    }

    [Fact]
    public async Task cancelling_requires_some_criteria()
    {
        await Should.ThrowAsync<ArgumentException>(() =>
            theHost.MessageBus().CancelScheduledAsync(new ScheduledMessageQuery()));
    }

    [Fact]
    public async Task the_test_message_context_records_cancellations()
    {
        var context = new TestMessageContext();

        await context.CancelScheduledGroupAsync("booking/1");
        var scheduled = await context.ScheduleWithCancellationAsync(new BookingReminder("1"), 1.Hours());
        await scheduled.RescheduleAsync(DateTimeOffset.UtcNow.AddHours(2));

        context.CancelledScheduledMessages.Single().GroupId.ShouldBe("booking/1");
        context.RescheduledScheduledMessages.Single().Query.MessageIds.ShouldBe(scheduled.EnvelopeIds.ToArray());
        context.ScheduledMessages().Single().Message.ShouldBeOfType<BookingReminder>();
    }
}

public record BookingReminder(string BookingId);

public record PartnerNotice(string BookingId);

public record PartnerAudit(string BookingId);

public record CancelBooking(string BookingId);

public record MoveBooking(string BookingId, DateTimeOffset NewTime);

public static class BookingReminderHandler
{
    private static readonly ConcurrentDictionary<string, TaskCompletionSource> _handled = new();

    private static TaskCompletionSource sourceFor(string bookingId) =>
        _handled.GetOrAdd(bookingId, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public static bool HasRun(string bookingId) => sourceFor(bookingId).Task.IsCompleted;

    public static Task WaitForAsync(string bookingId) => sourceFor(bookingId).Task.WaitAsync(15.Seconds());

    public static void Handle(BookingReminder reminder)
    {
        sourceFor(reminder.BookingId).TrySetResult();
    }
}

#region sample_cancel_and_reschedule_side_effects

public static class BookingCommandsHandler
{
    // Cancel every reminder still waiting for this booking
    public static CancelScheduled Handle(CancelBooking command)
        => CancelScheduled.ForGroup($"booking/{command.BookingId}");

    // Move them all to the new time instead
    public static RescheduleScheduled Handle(MoveBooking command)
        => RescheduleScheduled.ForGroup($"booking/{command.BookingId}", command.NewTime);
}

#endregion
