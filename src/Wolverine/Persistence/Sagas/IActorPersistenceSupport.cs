using JasperFx;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;

namespace Wolverine.Persistence.Sagas;

/// <summary>
///     GH-6255. Implemented by a saga persistence provider that can store <see cref="Actor" /> types. An actor keeps
///     its state in memory between messages and still saves it on every message, so its storage must refuse a write
///     from a stale copy: the saga store's optimistic concurrency check is the only fence between two copies of one
///     actor. A provider that does not implement this interface cannot store actors, and an actor type it would store
///     is refused at startup.
/// </summary>
public interface IActorPersistenceSupport
{
    /// <summary>
    ///     Why this provider cannot store <paramref name="actorType" /> as an actor, or null when it can. The usual
    ///     reason is a missing version check, such as a Marten document that does not implement
    ///     <c>JasperFx.IRevisioned</c>.
    /// </summary>
    string? WhyActorIsNotSupported(Type actorType, IServiceContainer container);

    /// <summary>
    ///     The frame that resolves an existing actor: the copy kept in memory, read with
    ///     <c>Wolverine.Actors.ActorExecution.TakeInMemory&lt;T&gt;(context)</c>, or else the one in storage. It must
    ///     declare everything the provider's own load frame declares, because the update frame that follows may use
    ///     it.
    /// </summary>
    Frame DetermineActorLoadFrame(IServiceContainer container, Type actorType, Variable actorId);

    /// <summary>
    ///     GH-6256. Load one actor outside of any message, with the version its storage holds, so a slot can load its
    ///     registered actors into memory when it starts. Null when the actor does not exist, or when this provider
    ///     cannot load it this way: the actor is then loaded by its next message instead.
    /// </summary>
    Task<Saga?> LoadActorAsync(Wolverine.Runtime.IWolverineRuntime runtime, Type actorType, object id, string? tenantId,
        CancellationToken token) => Task.FromResult<Saga?>(null);
}

/// <summary>
///     GH-6256. Implemented by a message store that keeps the lightweight saga tables, so an actor stored there can be
///     loaded outside of a message
/// </summary>
public interface ISagaStateLoader
{
    Task<Saga?> LoadSagaAsync(Type sagaType, Type idType, object id, CancellationToken token);
}
