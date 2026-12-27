using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs.TwoNodes;

// The actor of the specifications about a cluster of two nodes. It writes down, in its own stored state, the node
// that handled each of its messages

/// <summary>The name a node of the two-node application goes by</summary>
public record SpecNode(string Name);

public record LightBeacon([property: SagaIdentity] Guid BeaconId);

public record Signal([property: SagaIdentity] Guid BeaconId);

/// <summary>Has the beacon schedule a "dim" reminder for 15 minutes from now</summary>
public record DimLater([property: SagaIdentity] Guid BeaconId);

// A reminder's message is always for the actor whose reminder it is, so it needs no id of its own
public class DimBeacon;

/// <summary>One beacon. It keeps the name of the node that handled each of its messages, in order</summary>
// Ignored by conventional discovery so the other hosts in this assembly do not pick it up
[WolverineIgnore]
[Actor("beacon")]
public class Beacon : Actor
{
    public Guid Id { get; set; }
    public List<string> HandledOn { get; set; } = [];
    public string DimmedOn { get; set; } = "";

    public static Beacon Start(LightBeacon command, SpecNode node) => new() { Id = command.BeaconId, HandledOn = [node.Name] };

    public void Handle(Signal signal, SpecNode node) => HandledOn.Add(node.Name);

    public void Handle(DimLater command, SpecNode node, TimeProvider time)
    {
        HandledOn.Add(node.Name);
        ScheduleReminder("dim", new DimBeacon(), time.GetUtcNow().AddMinutes(15));
    }

    public void Handle(DimBeacon dim, SpecNode node) => DimmedOn = node.Name;
}
