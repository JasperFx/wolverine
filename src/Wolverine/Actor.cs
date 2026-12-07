namespace Wolverine;

/// <summary>
///     GH-6255. A stateful saga that Wolverine keeps in memory on exactly one node of the cluster. An actor uses the
///     same handler methods and conventions as any <see cref="Saga" /> (<c>Start</c>, <c>Handle</c>,
///     <c>NotFound</c>, <c>MarkCompleted()</c>), but its messages are routed to the one slot of the actor topology
///     that owns it, processed strictly in order from the actor's own mailbox, and handled against the copy kept in
///     memory instead of a copy loaded from storage for every message. Its state is still saved on every message, and
///     the saga's optimistic concurrency check is the fence against a stale copy.
/// </summary>
/// <remarks>
///     Actors are opt-in: an application with actor types must call <c>opts.UseActors(...)</c>. Name the actor with
///     <see cref="Actors.ActorAttribute" /> so renaming the class does not orphan the actors already stored.
/// </remarks>
public abstract class Actor : Saga
{
}
