using System.Runtime.CompilerServices;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;
using Wolverine.Runtime;

namespace Wolverine.RavenDb.Internals;

/// <summary>
///     GH-6952. Called by the generated handler code of actor types stored in RavenDB. Not meant for application code.
///     <para>
///         An actor's slot keeps a copy of it in memory between messages, and that copy is saved by a session that never
///         loaded it. RavenDB only fences a stale write when the session knows the change vector the entity was read at,
///         so the change vector of every saved copy is kept with it here and handed back to the next session. A copy
///         whose change vector is unknown is not used: the message loads the actor from RavenDB instead
///     </para>
/// </summary>
public static class RavenDbActorMemory
{
    private static readonly ConditionalWeakTable<object, string> _changeVectors = new();

    /// <summary>
    ///     The copy of the actor its slot keeps in memory, entered into <paramref name="session" /> at the change vector it
    ///     was last saved at, or null when there is no copy to use
    /// </summary>
    public static async Task<T?> TakeInMemoryAsync<T>(MessageContext context, IAsyncDocumentSession session, string id,
        CancellationToken cancellation) where T : Saga
    {
        var copy = Wolverine.Actors.ActorMemory.TakeInMemory<T>(context);
        if (copy == null) return null;

        if (!_changeVectors.TryGetValue(copy, out var changeVector)) return null;

        // Stored with its change vector, the save that follows is refused if any other writer saved the actor since
        await session.StoreAsync(copy, changeVector, id, cancellation).ConfigureAwait(false);
        return copy;
    }

    /// <summary>
    ///     Save the session's changes and keep the actor's new change vector with it. A save refused because the actor
    ///     changed since its copy was taken is a <see cref="SagaConcurrencyException" />, which the actor runtime retries
    ///     once against a fresh load
    /// </summary>
    public static async Task SaveChangesAsync(IAsyncDocumentSession session, MessageContext? context, object actor,
        CancellationToken cancellation)
    {
        try
        {
            if (context == null)
            {
                await session.SaveChangesAsync(cancellation).ConfigureAwait(false);
            }
            else
            {
                await RavenDbInboxMarking.SaveChangesAsync(session, context, cancellation).ConfigureAwait(false);
            }
        }
        catch (ConcurrencyException e)
        {
            Forget(actor);
            throw new SagaConcurrencyException(
                $"Actor {actor.GetType().FullName} with id {idOf(session, actor)} was saved by another writer since this copy of it was taken",
                e);
        }

        Remember(session, actor);
    }

    /// <summary>Keep the change vector <paramref name="session" /> holds for <paramref name="actor" /> with it</summary>
    internal static void Remember(IAsyncDocumentSession session, object actor)
    {
        string? changeVector;
        try
        {
            changeVector = session.Advanced.GetChangeVectorFor(actor);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            // Deleted, or never part of this session: there is nothing to save against. RavenDB's client says so with an
            // ArgumentException, and this runs after the commit: a message that completed its actor was dead-lettered
            changeVector = null;
        }

        if (changeVector == null)
        {
            Forget(actor);
        }
        else
        {
            _changeVectors.AddOrUpdate(actor, changeVector);
        }
    }

    private static string? idOf(IAsyncDocumentSession session, object actor)
    {
        try
        {
            return session.Advanced.GetDocumentId(actor);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    internal static void Forget(object actor) => _changeVectors.Remove(actor);

    /// <summary>For tests: the change vector kept with a copy, if any</summary>
    internal static string? ChangeVectorFor(object actor) =>
        _changeVectors.TryGetValue(actor, out var changeVector) ? changeVector : null;
}
