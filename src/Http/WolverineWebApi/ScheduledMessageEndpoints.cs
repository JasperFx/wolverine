using Marten;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;

namespace WolverineWebApi;

public record WebBookingReminder(string BookingId);

public static class WebBookingReminderHandler
{
    public static void Handle(WebBookingReminder reminder)
    {
    }
}

public class WebBooking
{
    public string Id { get; set; } = null!;
    public bool Cancelled { get; set; }
}

public record MoveWebBooking(DateTimeOffset NewTime);

#region sample_cancel_and_reschedule_scheduled_messages_from_http_endpoints

public static class ScheduledMessageEndpoints
{
    // Marten makes this endpoint transactional, so the reminders are cancelled once the booking change commits
    [WolverinePost("/bookings/{bookingId}/cancel")]
    public static CancelScheduled Cancel(string bookingId, IDocumentSession session)
    {
        session.Store(new WebBooking { Id = bookingId, Cancelled = true });
        return CancelScheduled.ForGroup($"booking/{bookingId}");
    }

    // No transaction here, so the reminders move right after the endpoint runs
    [NonTransactional]
    [WolverinePost("/bookings/{bookingId}/move")]
    public static RescheduleScheduled Move(string bookingId, MoveWebBooking request)
        => RescheduleScheduled.ForGroup($"booking/{bookingId}", request.NewTime);
}

#endregion
