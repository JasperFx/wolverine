using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Configuration;
using Wolverine.Persistence;

namespace Wolverine.Actors;

/// <summary>
///     GH-6941. Put on a parameter of an HTTP endpoint (or of a message handler that isn't the actor's own) to have it
///     loaded with the actor's last saved state through <see cref="IActorRegistry.StateAsync{TActor}" />: a copy of its
///     own, read from the actor's storage on whichever node runs the endpoint, without going through the actor's mailbox.
///     The actor is not loaded into memory or registered by the read.
/// </summary>
/// <remarks>
///     The identity is found as <c>[Entity]</c> finds it: the argument name given, then <c>{ActorType}Id</c>, then
///     <c>Id</c>, from a route value, query string or the request body. As with <c>[Entity]</c>, a missing actor answers
///     404 when the parameter is not nullable, or the endpoint gets null when it is; <see cref="EntityAttribute.OnMissing" />
///     and <see cref="EntityAttribute.Required" /> work the same way. An actor that belongs to a tenant is read from the
///     storage of the request's tenant. An event-sourced actor's state is its event stream, so it is refused.
/// </remarks>
public class ActorStateAttribute : EntityAttribute
{
    public ActorStateAttribute()
    {
    }

    /// <param name="argumentName">The route value, query string value or request member that holds the actor's identity</param>
    public ActorStateAttribute(string argumentName) : base(argumentName)
    {
    }

    public override Variable Modify(IChain chain, ParameterInfo parameter, IServiceContainer container,
        GenerationRules rules)
    {
        var actorType = parameter.ParameterType;
        if (!ActorTypes.IsActorType(actorType))
        {
            throw new InvalidActorException(
                $"[ActorState] on parameter '{parameter.Name}' of {DescribeMember(parameter)}: {actorType.FullNameInCode()} is not an actor type. Use [Entity] for anything else");
        }

        if (ActorTypes.IsEventSourcedActorType(actorType))
        {
            throw new InvalidActorException(
                $"[ActorState] on parameter '{parameter.Name}' of {DescribeMember(parameter)}: {actorType.FullNameInCode()} is an event-sourced actor, whose state is its event stream. Read the stream from the event store instead");
        }

        return base.Modify(chain, parameter, container, rules);
    }

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Closed over the actor type of an endpoint parameter, which the generated code roots; AOT consumers run pre-generated code via TypeLoadMode.Static.")]
    protected override Frame determineLoadFrame(IPersistenceFrameProvider provider, IServiceContainer container,
        ParameterInfo parameter, Variable identity)
    {
        var method = typeof(ActorStateReads).GetMethod(nameof(ActorStateReads.ReadAsync))!
            .MakeGenericMethod(parameter.ParameterType);

        var call = new MethodCall(typeof(ActorStateReads), method);

        // The identity as the endpoint found it. StateAsync() takes it as an object, and parses text by the actor type's
        // own identity type
        call.Arguments[1] = identity;
        return call;
    }
}

/// <summary>
///     GH-6941. Called by the code Wolverine generates for <see cref="ActorStateAttribute" />. Not meant for application
///     code: call <see cref="IActorRegistry.StateAsync{TActor}" /> instead
/// </summary>
public static class ActorStateReads
{
    public static Task<TActor?> ReadAsync<TActor>(IActorRegistry registry, object id, IMessageContext context,
        CancellationToken cancellation) where TActor : Saga
    {
        return registry.StateAsync<TActor>(id, context.TenantId, cancellation);
    }
}
