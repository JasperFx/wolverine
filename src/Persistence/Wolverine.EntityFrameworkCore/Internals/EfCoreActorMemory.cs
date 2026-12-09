using Microsoft.EntityFrameworkCore;
using Wolverine.Actors;
using Wolverine.Runtime;

namespace Wolverine.EntityFrameworkCore.Internals;

/// <summary>
///     GH-6355. Called by the generated handler code of actor types stored through EF Core. Not meant for application
///     code.
/// </summary>
public static class EfCoreActorMemory
{
    /// <summary>
    ///     Take the copy of the actor its slot keeps in memory, if any, and attach it to this message's
    ///     <see cref="DbContext" />. Attached as unchanged, the copy's concurrency token is the original value EF Core
    ///     checks when it saves the actor, so a copy that fell behind the stored row fails with a
    ///     <see cref="DbUpdateConcurrencyException" /> instead of overwriting it
    /// </summary>
    public static T? AttachInMemory<T>(MessageContext context, DbContext dbContext) where T : Saga
    {
        var actor = ActorMemory.TakeInMemory<T>(context);
        if (actor != null)
        {
            dbContext.Attach(actor);
        }

        return actor;
    }
}
