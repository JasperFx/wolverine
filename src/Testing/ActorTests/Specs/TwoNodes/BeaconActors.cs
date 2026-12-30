using System.Collections.Concurrent;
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

    public BeaconAnswer Handle(WhereWereYouLit question, SpecNode node) => new($"lit on {HandledOn[0]}, asked on {node.Name}");

    // Never answers: it only stops when its caller's time is up
    public async Task<BeaconAnswer> Handle(WatchTheHorizon question, CancellationToken cancellation)
    {
        await Task.Delay(Timeout.Infinite, cancellation);
        return new BeaconAnswer("a ship");
    }

    // GH-7088. A request answered from outside, by the keeper
    public void Handle(AskTheKeeper command, SpecNode node)
    {
        HandledOn.Add(node.Name);
        Request<CallTheKeeper, KeeperAnswered>(token => new CallTheKeeper(Id, token), TimeSpan.FromHours(1));
    }

    public string KeeperSaw { get; set; } = "";

    public void Handle(KeeperAnswered answer, SpecNode node)
    {
        HandledOn.Add(node.Name);
        KeeperSaw = answer.Saw;
    }
}

/// <summary>GH-6939. A question for the beacon, asked through its mailbox</summary>
public record WhereWereYouLit([property: SagaIdentity] Guid BeaconId);

/// <summary>GH-7088. A question the beacon never gets around to answering</summary>
public record WatchTheHorizon([property: SagaIdentity] Guid BeaconId);

public record BeaconAnswer(string Text);

/// <summary>GH-7088. Has the beacon ask its keeper, who is no Wolverine handler, what they see</summary>
public record AskTheKeeper([property: SagaIdentity] Guid BeaconId);

public record CallTheKeeper(Guid Beacon, string Token);

public record KeeperAnswered(string Saw);

/// <summary>GH-7088. The telephone: keeps the token each beacon's keeper was given</summary>
[WolverineIgnore]
public static class KeepersTelephone
{
    public static readonly ConcurrentDictionary<Guid, string> Tokens = new();

    public static void Handle(CallTheKeeper call) => Tokens[call.Beacon] = call.Token;
}
