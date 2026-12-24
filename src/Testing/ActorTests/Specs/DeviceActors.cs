using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// The actors the Bobcat specifications in this folder are written about. They are deliberately small and keep
// everything a specification asserts in their own state, so a specification reads the actor's stored state instead
// of a static record on the side

public record RegisterDevice([property: SagaIdentity] Guid DeviceId);

public record DeviceReading([property: SagaIdentity] Guid DeviceId, double Value);

public record DecommissionDevice([property: SagaIdentity] Guid DeviceId);

// A reminder's message is always for the actor whose reminder it is, so it needs no id of its own
public class DeviceWentQuiet;

public class CheckDeviceHealth;

/// <summary>
///     One device. It keeps every reading it was sent in the order it handled them, marks itself offline when it has
///     been quiet for 15 minutes, and checks its own health every minute
/// </summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("device")]
[ActorReminder("health-check", typeof(CheckDeviceHealth), IntervalSeconds = 60)]
public class Device : Actor
{
    public Guid Id { get; set; }
    public List<double> Readings { get; set; } = [];
    public bool Offline { get; set; }
    public int HealthChecks { get; set; }

    public static Device Start(RegisterDevice command) => new() { Id = command.DeviceId };

    public void Handle(DeviceReading reading, TimeProvider time)
    {
        Readings.Add(reading.Value);
        Offline = false;

        // One reminder per device under one name: scheduling it again replaces it
        ScheduleReminder("went-quiet", new DeviceWentQuiet(), time.GetUtcNow().AddMinutes(15));
    }

    public void Handle(DeviceWentQuiet quiet) => Offline = true;

    public void Handle(CheckDeviceHealth check) => HealthChecks++;

    public void Handle(DecommissionDevice command) => MarkCompleted();
}

public record Visit([property: SagaIdentity] Guid VisitorId);

/// <summary>A visitor that exists from its first visit on: no message has to create it first</summary>
[WolverineIgnore]
[Actor("visitor")]
public class Visitor : Actor
{
    public Guid Id { get; set; }
    public int Visits { get; set; }

    public void StartOrHandle(Visit visit)
    {
        Id = visit.VisitorId;
        Visits++;
    }
}
