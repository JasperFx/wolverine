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
