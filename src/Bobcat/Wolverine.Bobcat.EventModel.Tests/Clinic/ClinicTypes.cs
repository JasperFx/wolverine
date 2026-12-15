namespace Wolverine.Bobcat.EventModel.Tests.Clinic;

// GH-6009: the application a declared model names, for the pending-specification tests. The types exist, as they do
// in an application whose model is declared over real types; what the model declares by name only is stubbed by the
// scaffold's own plan in the tests that need it.
public record BookAppointment(Guid PatientId, DateTimeOffset At);

public record ConfirmAppointment(Guid AppointmentId);

public record CancelAppointment(Guid AppointmentId, string Reason);

public record AppointmentBooked(Guid PatientId, DateTimeOffset At);

public record AppointmentConfirmed;

public record AppointmentCancelled(string Reason);

public record SendReminder(Guid AppointmentId);

public class Appointment
{
    public Guid Id { get; set; }
    public bool Confirmed { get; set; }

    public void Apply(AppointmentConfirmed _) => Confirmed = true;
}

public class AppointmentCalendar
{
    public Guid Id { get; set; }
}

// GH-6509: streams the application keys by a string, a natural key the command carries rather than a Guid the handler
// mints. A practitioner is known by the number the medical register gives them, read from the class's own Id; a room by
// its code, a strong-typed id over a string the model declares with IdentifiedBy<RoomCode>()
public record RegisterPractitioner(string PractitionerId, string Name);

public record PractitionerRegistered(string Name);

public record SuspendPractitioner(string PractitionerId);

public record PractitionerSuspended;

public class Practitioner
{
    public string Id { get; set; } = "";
}

public class PractitionerRoster
{
    public string Id { get; set; } = "";
}

public readonly record struct RoomCode(string Value);

public record OpenRoom(RoomCode RoomId);

public record RoomOpened;

public record CloseRoom(RoomCode RoomId);

public record RoomClosed;

public class Room
{
    public bool Closed { get; set; }
}
