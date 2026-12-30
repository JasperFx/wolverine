using System.Collections.Concurrent;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// GH-6942 / GH-6943. The actor the mailbox limit, control lane and failure budget specifications are written about: a
// pump that takes readings, refuses a reading below zero, can be held in the middle of a slow reading, and tests itself
// every minute

public record InstallPump([property: SagaIdentity] Guid PumpId);

/// <summary>A reading below zero fails every attempt</summary>
public record PumpReading([property: SagaIdentity] Guid PumpId, double Value);

/// <summary>Taken only once the pump's valve (<see cref="Valve" />, keyed by the pump) is opened</summary>
public record PumpReadingSlowly([property: SagaIdentity] Guid PumpId, double Value);

/// <summary>Asked of a pump: take a reading and answer with every reading. A reading below zero fails</summary>
public record AskPumpReading([property: SagaIdentity] Guid PumpId, double Value);

public record PumpReadings(double[] Readings);

/// <summary>From now on the pump's self test fails</summary>
public record BreakPumpSelfTest([property: SagaIdentity] Guid PumpId);

public class RunPumpSelfTest;

[WolverineIgnore]
[Actor("pump")]
[ActorReminder("self-test", typeof(RunPumpSelfTest), IntervalSeconds = 60)]
public class Pump : Actor
{
    public Guid Id { get; set; }
    public List<double> Readings { get; set; } = [];
    public bool SelfTestBroken { get; set; }
    public int SelfTests { get; set; }

    /// <summary>How many readings each pump took, kept outside its state, which goes when the pump completes</summary>
    public static readonly ConcurrentDictionary<Guid, int> Taken = new();

    public static Pump Start(InstallPump command) => new() { Id = command.PumpId };

    public void Handle(PumpReading reading) => take(reading.Value);

    public async Task Handle(PumpReadingSlowly reading)
    {
        await Valve.PassageOf(Id);
        take(reading.Value);
    }

    public PumpReadings Handle(AskPumpReading reading)
    {
        take(reading.Value);
        return new PumpReadings(Readings.ToArray());
    }

    public void Handle(BreakPumpSelfTest command) => SelfTestBroken = true;

    public void Handle(RunPumpSelfTest test)
    {
        if (SelfTestBroken) throw new InvalidOperationException("The pump failed its self test");
        SelfTests++;
    }

    private void take(double value)
    {
        if (value < 0) throw new InvalidOperationException($"A pump cannot read {value}");
        Readings.Add(value);
        Taken.AddOrUpdate(Id, 1, (_, taken) => taken + 1);
    }
}
