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
        if (runtime is not WolverineRuntime { Actors: { } actors }) yield break;

        foreach (var type in actors.TypesHandling(messageType))
        {
            var slots = type.Topology.Slots
                .Select(x => (IMessageRoute)MessageRoute.For(messageType, x.Endpoint, runtime))
                .ToArray();

            yield return new ActorMessageRoute(type, slots);
        }
    }

    public bool IsAdditive => false;

    public RouteSourceDescriptor Describe(IWolverineRuntime runtime) => new()
    {
        Name = "Actors",
        Description =
            "Routes each message handled by an actor type to the slot of the actor topology that owns the actor, stamping the actor's identity on the envelope. Terminating: a message for an actor goes nowhere else.",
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
    private readonly IMessageRoute[] _slots;

    public ActorMessageRoute(ActorType type, IMessageRoute[] slots)
    {
        _type = type;
        _slots = slots;
    }

    public ActorType ActorType => _type;

    public Envelope CreateForSending(object message, DeliveryOptions? options, ISendingAgent localDurableQueue,
        WolverineRuntime runtime, string? topicName)
    {
        var copy = options?.Copy() ?? new DeliveryOptions();

        var id = _type.IdFor(message, copy.SagaId);
        if (id == null)
        {
            // A starting message whose handler makes up the actor's id. It runs in an arbitrary slot, which never keeps
            // the actor it creates in memory: its later messages carry the id and go to its real slot
            var anywhere = Random.Shared.Next(0, _slots.Length);
            return _slots[anywhere].CreateForSending(message, copy, localDurableQueue, runtime, topicName);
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

        copy.GroupId = placement;
        copy.Headers[EnvelopeConstants.ActorIdKey] = identity;

        var slot = ActorIdentity.SlotFor(ActorIdentity.PlacementHash(placement), _slots.Length);
        return _slots[slot].CreateForSending(message, copy, localDurableQueue, runtime, topicName);
    }

    public MessageSubscriptionDescriptor Describe()
    {
        return new MessageSubscriptionDescriptor
        {
            Description = $"Actor {_type.Alias} ({_type.Type.FullNameInCode()})",
            Endpoint = _type.Topology.Inner.Uri,
            Partitions = _slots.Select(x => x.Describe()).ToArray()
        };
    }
}
