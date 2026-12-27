using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// GH-6948. The actors the reminder policy specifications are written about. Like the Device, each keeps everything a
// specification asserts in its own state

public record InstallSensor([property: SagaIdentity] Guid SensorId);

/// <summary>Poll the sensor every few minutes from now on, with the policy given</summary>
public record PollSensorEvery([property: SagaIdentity] Guid SensorId, int Minutes, bool SkipMissed = false,
    int Times = 0, int JitterSeconds = 0, int DeliverWithinMinutes = 0, DateTimeOffset? Until = null);

/// <summary>Warn the sensor's owner once, at a time, within a delivery window if one is given</summary>
public record WarnOwnerAt([property: SagaIdentity] Guid SensorId, DateTimeOffset At, int DeliverWithinMinutes = 0);

// A reminder's message is always for the actor whose reminder it is, so it needs no id of its own
public class PollSensor;

public class WarnOwner;

/// <summary>One sensor, polled by a reminder it schedules itself</summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("sensor")]
public class Sensor : Actor
{
    public Guid Id { get; set; }
    public int Polls { get; set; }
    public int Warnings { get; set; }

    public static Sensor Start(InstallSensor command) => new() { Id = command.SensorId };

    public void Handle(PollSensorEvery command)
    {
        var policy = new ActorReminderPolicy
        {
            Missed = command.SkipMissed ? MissedReminders.Skip : MissedReminders.FireOnce,
            Times = command.Times > 0 ? command.Times : null,
            Jitter = command.JitterSeconds > 0 ? TimeSpan.FromSeconds(command.JitterSeconds) : null,
            DeliverWithin = command.DeliverWithinMinutes > 0 ? TimeSpan.FromMinutes(command.DeliverWithinMinutes) : null,
            Until = command.Until
        };

        ScheduleReminder("poll", new PollSensor(), TimeSpan.FromMinutes(command.Minutes), null, policy);
    }

    public void Handle(WarnOwnerAt command)
    {
        var policy = new ActorReminderPolicy
        {
            DeliverWithin = command.DeliverWithinMinutes > 0 ? TimeSpan.FromMinutes(command.DeliverWithinMinutes) : null
        };

        ScheduleReminder("warn", new WarnOwner(), command.At, policy);
    }

    public void Handle(PollSensor poll) => Polls++;

    public void Handle(WarnOwner warn) => Warnings++;
}

public record InstallBeacon([property: SagaIdentity] Guid BeaconId);

public class PingBeacon;

/// <summary>A beacon, whose reminder is declared on its type: every 5 minutes, skipping missed occurrences</summary>
[WolverineIgnore]
[Actor("beacon")]
[ActorReminder("ping", typeof(PingBeacon), IntervalSeconds = 300, SkipMissed = true)]
public class Beacon : Actor
{
    public Guid Id { get; set; }
    public int Pings { get; set; }

    public static Beacon Start(InstallBeacon command) => new() { Id = command.BeaconId };

    public void Handle(PingBeacon ping) => Pings++;
}
