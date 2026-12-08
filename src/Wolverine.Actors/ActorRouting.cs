using JasperFx.Core;
using JasperFx.Core.Reflection;
using Wolverine.Configuration.Capabilities;
using Wolverine.Runtime;
using Wolverine.Runtime.Routing;
using Wolverine.Transports.Sending;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. Routes every message an actor handles to the slot that owns the actor. Terminating: a message for an
///     actor goes nowhere else.
/// </summary>
internal sealed class ActorRouteSource : IMessageRouteSource
{
    public IEnumerable<IMessageRoute> FindRoutes(Type messageType, IWolverineRuntime runtime)
    {
        if (runtime is not WolverineRuntime { Actors: ActorRuntime actors }) yield break;

        foreach (var type in actors.TypesHandling(messageType))
        {
            // The actor topology is an ordinary global partitioned topology: its route takes the local shortcut to the
            // slot's companion queue when this node owns the slot, and goes through the slot's sharded endpoint when
            // another node does
            if (!type.Topology.Global.TryMatch(messageType, runtime, out var inner) || inner == null)
            {
                throw new InvalidActorException(
                    $"The actor topology does not route message type {messageType.FullNameInCode()} of actor type {type.Type.FullNameInCode()}");
            }

            yield return new ActorMessageRoute(type, inner);
        }
    }

    public bool IsAdditive => false;

    public RouteSourceDescriptor Describe(IWolverineRuntime runtime) => new()
    {
        Name = "Actors",
        Description =
            "Routes each message handled by an actor type through the actor's global partitioned topology to the slot that owns the actor, stamping the actor's identity on the envelope. Terminating: a message for an actor goes nowhere else.",
        IsAdditive = IsAdditive
    };
}

/// <summary>
///     GH-6255. Sends one message to its actor: works out the actor's identity from the message (or the saga id it is
///     sent with), stamps it on the envelope as <see cref="Envelope.ActorId" />, sets the <see cref="Envelope.GroupId" />
///     that places it, and sends it to that slot. An explicit group id that disagrees is refused, because the slot must
///     be a function of the actor id alone or two nodes could load the same actor.
/// </summary>
internal sealed class ActorMessageRoute : IMessageRoute
{
    private readonly ActorType _type;
    private readonly IMessageRoute _inner;

    public ActorMessageRoute(ActorType type, IMessageRoute inner)
    {
        _type = type;
        _inner = inner;
    }

    public ActorType ActorType => _type;

    public Envelope CreateForSending(object message, DeliveryOptions? options, ISendingAgent localDurableQueue,
        WolverineRuntime runtime, string? topicName)
    {
        var copy = options?.Copy() ?? new DeliveryOptions();

        var id = _type.IdFor(message, copy.SagaId);
        if (id == null)
        {
            // A starting message whose handler makes up the actor's id. Without a group id global partitioning sends it
            // to an arbitrary slot, which never keeps the actor it creates in memory: its later messages carry the id
            // and go to its real slot
            return _inner.CreateForSending(message, copy, localDurableQueue, runtime, topicName);
        }

        var identity = _type.IdentityFor(id, copy.TenantId);
        if (identity.Length > ActorIdentity.MaximumLength)
        {
            throw new InvalidActorException(
                $"The identity of actor {identity.Substring(0, 80)}... is {identity.Length} characters long, more than the {ActorIdentity.MaximumLength} an actor identity may have");
        }

        var placement = _type.PlacementKeyFor(identity, copy.TenantId);
        if (copy.GroupId.IsNotEmpty() && copy.GroupId != placement)
        {
            throw new InvalidActorException(
                $"Message {message.GetType().FullNameInCode()} for actor {identity} was sent with GroupId '{copy.GroupId}', but Wolverine places it with '{placement}'. An actor's slot depends only on the actor's identity, so do not set a GroupId on messages for actors.");
        }

        // The group id is what global partitioning hashes to pick the slot, the same hash ActorIdentity.PlacementHash
        // stores in the registry
        copy.GroupId = placement;
        copy.Headers[EnvelopeConstants.ActorIdKey] = identity;

        return _inner.CreateForSending(message, copy, localDurableQueue, runtime, topicName);
    }

    public MessageSubscriptionDescriptor Describe()
    {
        var inner = _inner.Describe();
        inner.Description = $"Actor {_type.Alias} ({_type.Type.FullNameInCode()}), {inner.Description}";
        return inner;
    }
}
