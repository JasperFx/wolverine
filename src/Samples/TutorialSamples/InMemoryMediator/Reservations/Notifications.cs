using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;
using Wolverine.Persistence;

namespace InMemoryMediator.Reservations;

// Notifications talk to slow, flaky systems outside this one, so they run on their own
// durable local queue ("notifications"), apart from the commands, and retry quickly on
// HttpRequestException before Wolverine's other error handling takes over.
// [StickyHandler] puts a handler on a named queue. (The old version of this sample used
// [LocalQueue] here, but that attribute belongs on a message type, not on a handler)
[StickyHandler("notifications")]
[RetryNow(typeof(HttpRequestException), 50, 100, 250)]
public static class ReservationAddedHandler
{
    public static void Handle(ReservationAdded added, ILogger logger)
        => logger.LogInformation("A new reservation with id {ReservationId} got added", added.ReservationId);
}

[StickyHandler("notifications")]
[RetryNow(typeof(HttpRequestException), 50, 100, 250)]
public static class ReservationConfirmedHandler
{
    public static Task Handle(ReservationConfirmed confirmed, [Entity] Reservation reservation, IRestaurantProxy restaurant)
        // Make a call to an external web service through a proxy
        => restaurant.NotifyRestaurant(reservation);
}

// A second handler for the same message. Wolverine 7 gives every handler type its own
// handler chain, and publishing ReservationConfirmed puts one copy on each one's queue
[StickyHandler("audit")]
public static class ReservationConfirmedAuditHandler
{
    public static void Handle(ReservationConfirmed confirmed, ILogger logger)
        => logger.LogInformation("Audit: reservation {ReservationId} confirmed", confirmed.ReservationId);
}

// Stands in for a client of the restaurant's own system
public interface IRestaurantProxy
{
    Task NotifyRestaurant(Reservation reservation);
}

public class RestaurantProxy(ILogger<RestaurantProxy> logger) : IRestaurantProxy
{
    public Task NotifyRestaurant(Reservation reservation)
    {
        logger.LogInformation("Sending reservation {ReservationId} to {Restaurant}", reservation.Id, reservation.RestaurantName);
        return Task.CompletedTask;
    }
}
