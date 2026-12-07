using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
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
        var slot = actors.SlotFor(type, identity, context.TenantId);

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

            // Completion deletes the actor's reminders with its registry row
            context.PendingActorReminders = null;
            slot.Reminders.RemoveActor(identity);
            await actors.CompleteAsync(identity, cancellation).ConfigureAwait(false);
            return;
        }

        if (ours)
        {
            activation!.Retain(actor);
        }

        await applyPendingRemindersAsync(context, actors, slot, cancellation).ConfigureAwait(false);

        if (ours)
        {
            await actors.RegisterAsync(activation!, type, id, context.TenantId, cancellation).ConfigureAwait(false);
            return;
        }

        await actors.RegisterAsync(identity, type, id, context.TenantId, cancellation).ConfigureAwait(false);
    }

    // GH-6257. The message succeeded: its reminder changes are committed (or, when the actor's transaction could not reach
    // the reminder table, are written now), and the slot's memory follows them
    private static async ValueTask applyPendingRemindersAsync(MessageContext context, ActorRuntime actors,
        ActorSlot slot, CancellationToken cancellation)
    {
        var pending = context.PendingActorReminders;
        context.PendingActorReminders = null;
        if (pending == null) return;

        if (!pending.Written && actors.Store.Enabled)
        {
            try
            {
                await actors.Store.ApplyReminderChangesAsync(pending.Changes, cancellation).ConfigureAwait(false);
            }
            catch (Exception e) when (!cancellation.IsCancellationRequested)
            {
                actors.Runtime.Logger.LogError(e,
                    "Could not write the reminder changes of actor {Actor}, whose own transaction could not reach the reminder table",
                    pending.ActorUri);
                return;
            }
        }

        slot.Reminders.Apply(pending.Changes);
    }

    /// <summary>
    ///     GH-6257. Write the reminder changes of the message being handled into the actor's own transaction, just before
    ///     the actor is saved: the reminders the actor scheduled or cancelled, the declared reminders of a new actor, and
    ///     the next occurrence of the reminder this message delivers. Where the transaction cannot reach the reminder
    ///     table they are written right after the commit instead
    /// </summary>
    public static async ValueTask FlushRemindersAsync(MessageContext context, Saga? saga, bool isNew,
        CancellationToken cancellation)
    {
        if (saga is not Actor actor) return;

        var requests = actor.TakeReminderRequests();
        if (actor.IsCompleted()) return;

        if (context.Runtime is not WolverineRuntime { Actors: { } actors }) return;
        var type = actors.TypeFor(actor.GetType());
        var id = type?.IdOf(actor);
        if (type == null || id == null) return;

        var identity = type.IdentityFor(id, context.TenantId);
        var now = DateTimeOffset.UtcNow;

        // Later changes to the same reminder win: declared, then the delivered reminder's next occurrence, then whatever
        // the actor asked for itself
        var changes = new Dictionary<string, ActorReminderChange>();

        if (isNew)
        {
            foreach (var reminder in type.DeclaredReminders(identity, id, context.TenantId, now))
            {
                changes[reminder.Name] = ActorReminderChange.Replace(reminder);
            }
        }

        if (context.Envelope?.ActorReminderTick is { } delivered && delivered.ActorUri == identity)
        {
            var next = delivered.NextAfter(now);
            changes[delivered.Name] = next.HasValue
                ? ActorReminderChange.Replace(delivered with { NextDue = next.Value })
                : ActorReminderChange.Delete(identity, delivered.Name);
        }

        if (requests != null)
        {
            foreach (var request in requests)
            {
                changes[request.Name] = request.IsCancel
                    ? ActorReminderChange.Delete(identity, request.Name)
                    : ActorReminderChange.Replace(request.ToReminder(type, identity, context.TenantId, now));
            }
        }

        if (changes.Count == 0) return;

        var list = changes.Values.ToArray();
        var written = context.Transaction is IActorReminderTransaction transaction &&
                      await transaction.TryApplyActorReminderChangesAsync(list, cancellation).ConfigureAwait(false);

        context.PendingActorReminders = new PendingActorReminders(identity, list, written);
    }
}

/// <summary>
///     GH-6257. Writes an actor's reminder changes just before the actor is saved, in the same transaction
/// </summary>
internal class FlushActorRemindersFrame : AsyncFrame
{
    private readonly Variable _actor;
    private readonly bool _isNew;
    private Variable? _context;
    private Variable? _cancellation;

    public FlushActorRemindersFrame(Variable actor, bool isNew)
    {
        _actor = actor;
        _isNew = isNew;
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
        writer.WriteComment("Write the actor's reminder changes in the same transaction as the actor");
        writer.Write(
            $"await {typeof(ActorExecution).FullNameInCode()}.{nameof(ActorExecution.FlushRemindersAsync)}({_context!.Usage}, {_actor.Usage}, {(_isNew ? "true" : "false")}, {_cancellation!.Usage}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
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
