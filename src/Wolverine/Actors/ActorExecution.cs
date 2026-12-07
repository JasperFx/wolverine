using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Runtime;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. Called by the generated handler code of <see cref="Actor" /> types. Not meant for application code.
/// </summary>
public static class ActorExecution
{
    /// <summary>
    ///     The copy of the actor that its slot keeps in memory, taken out for this one message, or null when the slot
    ///     has none (the actor is not loaded yet, the last message for it failed, or the message did not come through
    ///     the actor's mailbox at all). Taking it leaves nothing behind: the copy only goes back after the message
    ///     succeeded, so any failure evicts it and the retry loads the actor from storage.
    /// </summary>
    public static T? TakeInMemory<T>(MessageContext context) where T : Saga
    {
        var activation = context.Envelope?.ActorActivation;
        return activation?.Take() as T;
    }

    /// <summary>
    ///     Keep the actor in memory after its message succeeded, or forget it if the message completed it
    /// </summary>
    public static async ValueTask RetainAsync(MessageContext context, Saga? actor, CancellationToken cancellation)
    {
        if (actor == null) return;

        var activation = context.Envelope?.ActorActivation;
        if (context.Runtime is not WolverineRuntime { Actors: { } actors })
        {
            activation?.Evict();
            return;
        }

        var type = actors.TypeFor(actor.GetType());
        var id = type?.IdOf(actor);
        if (type == null || id == null)
        {
            activation?.Evict();
            return;
        }

        var identity = type.IdentityFor(id, context.TenantId);

        // A starting message that carried no actor id went to an arbitrary slot, and InvokeAsync() runs a message
        // outside any mailbox. The actor belongs to the slot its real identity hashes to, so only its own activation
        // may keep a copy; the registry is kept up to date either way
        var ours = activation != null && identity == activation.ActorUri;

        if (actor.IsCompleted())
        {
            if (ours)
            {
                activation!.Evict();
                activation.IsRegistered = false;
            }

            await actors.CompleteAsync(identity, cancellation).ConfigureAwait(false);
            return;
        }

        if (ours)
        {
            activation!.Retain(actor);
            await actors.RegisterAsync(activation, type, id, context.TenantId, cancellation).ConfigureAwait(false);
            return;
        }

        await actors.RegisterAsync(identity, type, id, context.TenantId, cancellation).ConfigureAwait(false);
    }
}

/// <summary>
///     GH-6255. The last frame of an actor's generated handler: hand the actor back to its slot's memory
/// </summary>
internal class RetainActorFrame : AsyncFrame
{
    private readonly Variable _actor;
    private Variable? _context;
    private Variable? _cancellation;

    public RetainActorFrame(Variable actor)
    {
        _actor = actor;
        uses.Add(actor);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Keep the actor in memory for its next message, now that this one succeeded");
        writer.Write(
            $"await {typeof(ActorExecution).FullNameInCode()}.{nameof(ActorExecution.RetainAsync)}({_context!.Usage}, {_actor.Usage}, {_cancellation!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }
}
