using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// Actors wave 2. The actor the call chain specifications are written about: a switchboard that writes down the call
// chain of every call it is put through, so a specification reads what arrived from the actor's own stored state

public record PutCallThrough([property: SagaIdentity] Guid SwitchboardId);

public record LogCall([property: SagaIdentity] Guid SwitchboardId);

/// <summary>
///     Writes down the call chain (<see cref="ActorCallChain" />) of each call it handles, "(none)" for a call that
///     carries none. Putting a call through also logs it, by a message it sends to itself
/// </summary>
[WolverineIgnore]
[Actor("switchboard")]
public class Switchboard : Actor
{
    public const string NoChain = "(none)";

    public Guid Id { get; set; }
    public List<string> CallChains { get; set; } = [];

    public LogCall StartOrHandle(PutCallThrough call, Envelope envelope)
    {
        Id = call.SwitchboardId;
        CallChains.Add(chainOf(envelope));
        return new LogCall(call.SwitchboardId);
    }

    public void Handle(LogCall call, Envelope envelope) => CallChains.Add(chainOf(envelope));

    private static string chainOf(Envelope envelope)
    {
        var chain = ActorCallChain.Of(envelope);
        return chain.Count == 0 ? NoChain : string.Join(" ", chain);
    }
}
