using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json.Serialization;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// The actor of the specifications about invoking a message for an actor, and about members that are not saved.
// Like the device, it keeps what a specification asserts in its own stored state

public record InstallGauge([property: SagaIdentity] Guid GaugeId);

public record RecordPressure([property: SagaIdentity] Guid GaugeId, double Value);

/// <summary>Records a pressure, and takes as long over it as the valve is held shut</summary>
public record RecordPressureSlowly([property: SagaIdentity] Guid GaugeId, double Value);

/// <summary>Records a pressure after this many milliseconds</summary>
public record RecordPressureAfter([property: SagaIdentity] Guid GaugeId, double Value, int Milliseconds);

/// <summary>Has one gauge invoke a pressure for another, inside its own handler</summary>
public record RelayPressure([property: SagaIdentity] Guid GaugeId, Guid To, double Value);

/// <summary>A gauge's ping invokes a pong for the other gauge, whose handler invokes an echo for the first</summary>
public record Ping([property: SagaIdentity] Guid GaugeId, Guid Other);

public record Pong([property: SagaIdentity] Guid GaugeId, Guid Origin);

public record Echo([property: SagaIdentity] Guid GaugeId);

/// <summary>Has the gauge write down the pressure it last saw, which it keeps in a member that is not saved</summary>
public record NoteLastSeen([property: SagaIdentity] Guid GaugeId);

/// <summary>Fails on its first attempt. The retry writes down the pressure the gauge last saw</summary>
public record JamGauge([property: SagaIdentity] Guid GaugeId);

public class GaugeJammedException() : Exception("The gauge jammed");

/// <summary>
///     One pressure gauge. It keeps every pressure it recorded in the order it handled them. The pressure it last saw
///     is a member that is not saved with its state, so it is only as old as the copy of the gauge in memory
/// </summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("gauge")]
public class Gauge : Actor
{
    public const string Nothing = "nothing";

    public Guid Id { get; set; }
    public List<double> Pressures { get; set; } = [];
    public int Relays { get; set; }
    public int Pings { get; set; }
    public int Pongs { get; set; }
    public int Echoes { get; set; }

    /// <summary>What <see cref="LastSeen" /> was when the gauge was last asked to write it down</summary>
    public string NotedLastSeen { get; set; } = "";

    /// <summary>Not saved: lost whenever the gauge leaves memory</summary>
    [JsonIgnore]
    public double? LastSeen { get; set; }

    public static Gauge Start(InstallGauge command) => new() { Id = command.GaugeId };

    public void Handle(RecordPressure command) => record(command.Value);

    public async Task Handle(RecordPressureSlowly command)
    {
        await Valve.PassageOf(Id);
        record(command.Value);
    }

    public async Task Handle(RecordPressureAfter command)
    {
        await Task.Delay(command.Milliseconds);
        record(command.Value);
    }

    public async Task Handle(RelayPressure command, IMessageBus bus)
    {
        await bus.InvokeAsync(new RecordPressure(command.To, command.Value));
        Relays++;
    }

    public async Task Handle(Ping command, IMessageBus bus)
    {
        Pings++;
        await bus.InvokeAsync(new Pong(command.Other, Id));
    }

    public async Task Handle(Pong command, IMessageBus bus)
    {
        Pongs++;
        await bus.InvokeAsync(new Echo(command.Origin));
    }

    public void Handle(Echo command) => Echoes++;

    public void Handle(NoteLastSeen command) => noteLastSeen();

    [RetryNow(typeof(GaugeJammedException), 50)]
    public void Handle(JamGauge command, Envelope envelope)
    {
        if (envelope.Attempts <= 1) throw new GaugeJammedException();

        noteLastSeen();
    }

    private void record(double value)
    {
        Pressures.Add(value);
        LastSeen = value;
    }

    private void noteLastSeen() =>
        NotedLastSeen = LastSeen?.ToString(CultureInfo.InvariantCulture) ?? Nothing;
}

/// <summary>
///     Where a specification holds a gauge's slow recordings for as long as it likes, and counts how many are waiting.
///     Only a control: nothing a specification asserts is kept here
/// </summary>
public static class Valve
{
    private sealed class Hold
    {
        public readonly TaskCompletionSource Opened = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Waiting;
        public int Passages;
    }

    private static readonly ConcurrentDictionary<Guid, Hold> Holds = new();

    /// <summary>Hold the gauge's slow recordings until <see cref="Open" /></summary>
    public static void Shut(Guid gauge) => Holds[gauge] = new Hold();

    /// <summary>How many of the gauge's slow recordings have started and are waiting</summary>
    public static int WaitingAt(Guid gauge) => Holds.TryGetValue(gauge, out var hold) ? Volatile.Read(ref hold.Waiting) : 0;

    /// <summary>How many times the gauge's slow recording has run since the valve was shut, open or not</summary>
    public static int PassagesAt(Guid gauge) => Holds.TryGetValue(gauge, out var hold) ? Volatile.Read(ref hold.Passages) : 0;

    public static void Open(Guid gauge)
    {
        if (Holds.TryGetValue(gauge, out var hold)) hold.Opened.TrySetResult();
    }

    internal static Task PassageOf(Guid gauge)
    {
        if (!Holds.TryGetValue(gauge, out var hold)) return Task.CompletedTask;

        Interlocked.Increment(ref hold.Passages);
        if (hold.Opened.Task.IsCompleted) return Task.CompletedTask;

        Interlocked.Increment(ref hold.Waiting);
        return hold.Opened.Task;
    }
}
