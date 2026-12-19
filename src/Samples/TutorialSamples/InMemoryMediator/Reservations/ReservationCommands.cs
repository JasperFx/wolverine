using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;
using Wolverine.Persistence;

namespace InMemoryMediator.Reservations;

// The caller picks the id, so it can confirm the reservation later
// without waiting for the AddReservation command to be handled
public record AddReservation(Guid ReservationId, string RestaurantName, DateTimeOffset Time);

public record ConfirmReservation(Guid ReservationId);

public record ReservationAdded(Guid ReservationId);

public record ReservationConfirmed(Guid ReservationId);

public static class AddReservationHandler
{
    public static (ReservationAdded, Insert<Reservation>) Handle(AddReservation command)
    {
        var reservation = new Reservation
        {
            Id = command.ReservationId,
            Time = command.Time,
            RestaurantName = command.RestaurantName
        };

        return (new ReservationAdded(reservation.Id), Storage.Insert(reservation));
    }
}

public static class ConfirmReservationHandler
{
    // [Entity] loads the Reservation by the command's ReservationId
    public static (ReservationConfirmed, Update<Reservation>) Handle(
        ConfirmReservation command,
        [Entity] Reservation reservation)
    {
        reservation.IsConfirmed = true;

        // Kicking out a "cascaded" message
        return (new ReservationConfirmed(reservation.Id), Storage.Update(reservation));
    }
}

public static class ReservationEndpoints
{
    [WolverineGet("/reservations/{id}")]
    public static Reservation Get([Entity] Reservation reservation) => reservation;
}
