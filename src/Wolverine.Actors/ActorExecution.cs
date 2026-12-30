using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. Called by the generated handler code of <see cref="Actor" /> and <see cref="EventSourcedActor" />
///     types. Not meant for application code.
/// </summary>
public static class ActorExecution
{
    /// <summary>
    ///     GH-6416. A test seam: awaited with the actor's identity after a message's reminder changes were applied, which
    ///     is the last thing an actor message does before its transaction commits
    /// </summary>
    internal static Func<string, Task>? AfterRemindersAppliedForTesting;

    /// <summary>
    ///     GH-6957. Run the actor's <c>OnActivated</c> method if this copy of the actor has not been activated yet: it was
    ///     just loaded from storage, by this message or by its slot when the slot started, or it is the copy a
    ///     <c>Start</c> left in memory. A copy that has been activated goes straight on. A failure is the message's
    ///     failure: the handler is not called on a copy that was not prepared, and the copy is not kept
    /// </summary>
    public static ValueTask ActivateAsync(MessageContext context, Saga? actor, CancellationToken cancellation)
    {
        if (actor is not IActorCopy copy || copy.IsActivated()) return ValueTask.CompletedTask;

        if (context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors } runtime ||
            actors.TypeFor(actor.GetType())?.Lifecycle is not { } lifecycle)
        {
            copy.MarkActivated(true);
            return ValueTask.CompletedTask;
        }

        // An actor type with only OnPassivating: the copy still counts as activated, so OnPassivating runs for it
        if (!lifecycle.HasOnActivated)
        {
            copy.MarkActivated(true);
            return ValueTask.CompletedTask;
        }

        return activateAsync(runtime, lifecycle, actor, copy, context.TenantId, cancellation);
    }

    private static async ValueTask activateAsync(WolverineRuntime runtime, ActorLifecycle lifecycle, Saga actor,
        IActorCopy copy, string? tenantId, CancellationToken cancellation)
    {
        await lifecycle.ActivatedAsync(runtime, actor, tenantId, cancellation).ConfigureAwait(false);

        // Only now: a copy whose OnActivated threw is never handed to a handler, and is not kept
        copy.MarkActivated(true);
    }

    /// <summary>
    ///     Keep the actor in memory after its message succeeded, or forget it if the message completed it
    /// </summary>
    public static ValueTask RetainAsync(MessageContext context, Saga? actor, CancellationToken cancellation)
    {
        if (actor == null) return ValueTask.CompletedTask;

        var activation = context.Envelope?.ActorActivation as ActorActivation;
        if (context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors })
        {
            activation?.Evict();
            return ValueTask.CompletedTask;
        }

        var type = actors.TypeFor(actor.GetType());
        var id = type?.IdOf(actor);
        if (type == null || id == null)
        {
            activation?.Evict();
            return ValueTask.CompletedTask;
        }

        return afterSuccessAsync(context, actors, type, id, actor, actor.IsCompleted(), cancellation);
    }

    /// <summary>
    ///     GH-6258 / C4. Called just before an event-sourced actor's stream is fetched for writing: when the message came
    ///     through the actor's own mailbox, the event store's write cache serves this actor from the copy its slot keeps
    ///     in memory (<see cref="ActorAggregateWriteCache" />), and gets the fast-forwarded copy back after the commit
    /// </summary>
    /// <param name="rebuilt">GH-7097. What <see cref="RebuildEventSourcedAsync" /> returned for this message</param>
    public static void EnterEventSourced(MessageContext context, Type actorType, object? actorId,
        RebuiltActor? rebuilt = null)
    {
        // GH-7097. Under ReloadOnEveryMessage the fetch is served the rebuilt actor, in or out of the mailbox. The slot
        // has no copy to give and keeps none
        if (rebuilt != null)
        {
            ActorAggregateWriteCache.Enter(null, actorType, ActorIdentity.IdToString(actorId!), rebuilt);
            return;
        }

        var activation = context.Envelope?.ActorActivation as ActorActivation;
        if (activation == null || actorId == null || context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors })
        {
            ActorAggregateWriteCache.Leave();
            return;
        }

        var type = actors.TypeFor(actorType);
        var id = ActorIdentity.IdToString(actorId);

        // A starting message that carried no actor id ran in an arbitrary slot, which must not keep the actor
        if (type == null || type.IdentityFor(id, context.TenantId) != activation.ActorUri)
        {
            ActorAggregateWriteCache.Leave();
            return;
        }

        ActorAggregateWriteCache.Enter(activation, actorType, id);
    }

    /// <summary>
    ///     GH-7097. With <see cref="ActorOptions.ReloadOnEveryMessage" /> on, the actor rebuilt from its stream's events
    ///     alone, for a store whose fetch would read the inline snapshot instead. The snapshot can hold a member a handler
    ///     changed without an event, which is the mistake the switch is there to catch. Null with the switch off, for a
    ///     store that folds the events itself, and for an actor that does not exist
    /// </summary>
    public static ValueTask<RebuiltActor?> RebuildEventSourcedAsync(MessageContext context, Type actorType,
        object? actorId, CancellationToken cancellation)
    {
        if (actorId == null || context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors } runtime ||
            !actors.Options.ReloadOnEveryMessage ||
            actors.TypeFor(actorType)?.Persistence is not IEventSourcingFrameProvider eventStore)
        {
            return ValueTask.FromResult<RebuiltActor?>(null);
        }

        return rebuildAsync(runtime, eventStore, actorType, actorId, context.TenantId, cancellation);
    }

    private static async ValueTask<RebuiltActor?> rebuildAsync(WolverineRuntime runtime,
        IEventSourcingFrameProvider eventStore, Type actorType, object actorId, string? tenantId,
        CancellationToken cancellation)
    {
        // The rebuild stops at this version, so the two reads agree whatever is appended between them. If the stream has
        // moved on by the time of the fetch, the fetch does not take the rebuilt actor
        var version = await eventStore.FindSnapshottedStreamVersionAsync(runtime, actorId, tenantId, cancellation)
            .ConfigureAwait(false);
        if (version is not > 0) return null;

        var actor = await eventStore.AggregateStreamAsync(runtime, actorType, actorId, version.Value, tenantId, cancellation)
            .ConfigureAwait(false) as Saga;

        return actor == null ? null : new RebuiltActor(actor, version.Value);
    }

    /// <summary>
    ///     GH-6258. As <see cref="RetainAsync" /> for an event-sourced actor, which is never kept in memory: keep its
    ///     registry row and reminders up to date once its message succeeded
    /// </summary>
    public static ValueTask RetainEventSourcedAsync<TActor>(MessageContext context, IEventStream<TActor> stream,
        TActor? actor, object actorId, CancellationToken cancellation) where TActor : EventSourcedSaga
    {
        // Nothing was there and nothing was started: a NotFound or a discarded message
        if (actor == null && stream.Events.Count == 0) return ValueTask.CompletedTask;

        if (context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors }) return ValueTask.CompletedTask;
        var type = actors.TypeFor(typeof(TActor));
        if (type == null) return ValueTask.CompletedTask;

        var completed = isCompleted(stream, actor);
        var id = ActorIdentity.IdToString(actorId);
        if (!completed) keepWhatTheStoreDidNotWriteBack(context, type, id, stream, actor);

        return afterSuccessAsync(context, actors, type, id, actor, completed, cancellation);
    }

    /// <summary>
    ///     GH-7072. The event store hands the actor back to its activation after the commit (ActorAggregateWriteCache).
    ///     Marten hands back only the instance its inline projection stored, and a message whose events have no Apply
    ///     method on the actor stores nothing, so Marten wrote nothing back and the actor left memory. Polecat and Fisher
    ///     write back the instance they fetched either way. Such events change nothing the actor keeps, so the instance
    ///     the message ran against is the actor at the committed version, and it is kept as Polecat and Fisher keep it.
    ///     A failed commit never reaches this, and an activation that already holds the actor keeps what the store gave it
    /// </summary>
    private static void keepWhatTheStoreDidNotWriteBack<TActor>(MessageContext context, ActorType type, string id,
        IEventStream<TActor> stream, TActor? actor) where TActor : EventSourcedSaga
    {
        // GH-7090. No store handed out an aggregate, so this message created the actor. Whatever instance its Start or
        // StartOrHandle ran on was made by the generated code and never had the starting events applied, so it is not the
        // actor at the committed version. The next message loads the actor from the store
        if (stream.Aggregate == null) return;

        if (actor == null || stream.Events.Count == 0 || stream.CurrentVersion is not { } committed || committed <= 0) return;
        if (context.Envelope?.ActorActivation is not ActorActivation activation || activation.IsLoaded) return;
        if (type.IdentityFor(id, context.TenantId) != activation.ActorUri) return;

        activation.RetainEventSourced(actor, committed);
    }

    private static bool isCompleted<TActor>(IEventStream<TActor> stream, TActor? actor) where TActor : EventSourcedSaga
    {
        return (actor?.IsCompleted() ?? false) || stream.Events.Any(x => x.Data is SagaCompleted or Archived);
    }

    private static async ValueTask afterSuccessAsync(MessageContext context, ActorRuntime actors, ActorType type,
        string id, Saga? actor, bool completed, CancellationToken cancellation)
    {
        var activation = context.Envelope?.ActorActivation as ActorActivation;
        var identity = type.IdentityFor(id, context.TenantId);
        var slot = actors.SlotFor(type, identity, context.TenantId);

        // A starting message that carried no actor id went to an arbitrary slot, and InvokeAsync() runs a message
        // outside any mailbox. The actor belongs to the slot its real identity hashes to, so only its own activation
        // may keep a copy; the registry is kept up to date either way
        var ours = activation != null && identity == activation.ActorUri;

        // GH-6259. A long-running step this message ran ends as Completed
        if (activation != null) activation.MessageSucceeded = true;

        if (completed)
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

        // GH-6258 / C4. An event-sourced actor is kept in memory by the event store's write cache instead, which hands it
        // back fast-forwarded after the commit (ActorAggregateWriteCache)
        if (ours && actor != null && actor is not EventSourcedSaga)
        {
            activation!.Retain(actor);
        }

        await applyPendingRemindersAsync(context, actors, slot, cancellation).ConfigureAwait(false);
        if (AfterRemindersAppliedForTesting is { } seam) await seam(identity).ConfigureAwait(false);

        if (ours)
        {
            // GH-6416. A message running when the actor's tenant was purged does not register the actor again. A purge
            // that marks it after the look below deletes the row itself, after this write, unless it marked it before
            // the second look, which then deletes the row the write brought back
            if (activation!.PurgedWhileRunning) return;

            await actors.RegisterAsync(activation, type, id, context.TenantId, cancellation).ConfigureAwait(false);

            if (activation.PurgedWhileRunning) await actors.ForgetRegistrationAsync(activation, cancellation).ConfigureAwait(false);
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

        // GH-6412. The actor's tenant was purged after this message wrote its reminder changes into its transaction
        if (purgedWhileRunning(context, pending.ActorUri))
        {
            await takeBackAsync(context, actors, pending, false, cancellation).ConfigureAwait(false);
            return;
        }

        var writtenHere = false;
        if (!pending.Written && actors.Store.Enabled)
        {
            try
            {
                await actors.Store.ApplyReminderChangesAsync(pending.Changes, cancellation).ConfigureAwait(false);
                writtenHere = true;
            }
            catch (StaleActorReminderException) when (!cancellation.IsCancellationRequested)
            {
                // Another node has moved the delivered reminder on. The message is committed all the same, so everything
                // else it changed still applies. The mailbox reads the reminder it left alone again
                var others = pending.Changes.Where(x => x.IfStillDueAt == null).ToArray();
                context.PendingActorReminders = others.Length == 0 ? null : pending with { Changes = others };
                await applyPendingRemindersAsync(context, actors, slot, cancellation).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (!cancellation.IsCancellationRequested)
            {
                actors.Runtime.Logger.LogError(e,
                    "Could not write the reminder changes of actor {Actor}, whose own transaction could not reach the reminder table",
                    pending.ActorUri);
                return;
            }
        }

        // Asked under the lock the purge forgets reminders under, so a purge never lands between the check and the change
        if (!slot.Reminders.Apply(pending.Changes, () => !purgedWhileRunning(context, pending.ActorUri)))
        {
            await takeBackAsync(context, actors, pending, writtenHere, cancellation).ConfigureAwait(false);
            return;
        }

        // GH-6416. This was the last look before the commit. A purge that lands from here until the commit deletes the
        // tenant's rows before this message's new reminders are visible to it, so look once more after the commit: either
        // the purge marked this message by then and its reminders are deleted here, or it marks it later and its own
        // delete, which waits for every node's mark, runs after the commit and sees them
        if (pending.Written && actors.Store.Enabled &&
            context.Envelope?.ActorActivation is ActorActivation activation && activation.ActorUri == pending.ActorUri &&
            pending.Changes.Any(x => x.Upsert != null))
        {
            context.ApplyScheduledChangeAfterCommit(token => takeBackAfterCommitAsync(activation, actors, pending, token));
        }
    }

    private static async Task takeBackAfterCommitAsync(ActorActivation activation, ActorRuntime actors,
        PendingActorReminders pending, CancellationToken cancellation)
    {
        if (!activation.PurgedWhileRunning) return;

        var deletes = pending.Changes.Where(x => x.Upsert != null)
            .Select(x => ActorReminderChange.Delete(x.ActorUri, x.Name))
            .ToArray();

        try
        {
            await actors.Store.ApplyReminderChangesAsync(deletes, cancellation).ConfigureAwait(false);
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested)
        {
            actors.Runtime.Logger.LogError(e,
                "Could not delete the reminders actor {Actor} committed after its tenant was purged", pending.ActorUri);
        }
    }

    // GH-6412. Whether the actor's tenant was purged after the message running now was taken from its mailbox
    private static bool purgedWhileRunning(MessageContext context, string identity) =>
        context.Envelope?.ActorActivation is ActorActivation activation && activation.ActorUri == identity &&
        activation.PurgedWhileRunning;

    // GH-6412. Delete the reminders a message wrote after its actor's tenant was purged: in the message's own transaction,
    // which has not committed yet, or straight in the store when they were written there outside it
    private static async ValueTask takeBackAsync(MessageContext context, ActorRuntime actors,
        PendingActorReminders pending, bool writtenHere, CancellationToken cancellation)
    {
        var deletes = pending.Changes.Where(x => x.Upsert != null)
            .Select(x => ActorReminderChange.Delete(x.ActorUri, x.Name))
            .ToArray();
        if (deletes.Length == 0) return;

        try
        {
            if (pending.Written && context.Transaction is IActorReminderTransaction transaction)
            {
                await transaction.TryApplyActorReminderChangesAsync(deletes, cancellation).ConfigureAwait(false);
            }
            else if (writtenHere)
            {
                await actors.Store.ApplyReminderChangesAsync(deletes, cancellation).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (!cancellation.IsCancellationRequested)
        {
            actors.Runtime.Logger.LogError(e,
                "Could not delete the reminders actor {Actor} wrote after its tenant was purged", pending.ActorUri);
        }
    }

    /// <summary>
    ///     GH-6257. Write the reminder changes of the message being handled into the actor's own transaction, just before
    ///     the actor is saved: the reminders the actor scheduled or cancelled, the declared reminders of a new actor, and
    ///     the next occurrence of the reminder this message delivers. Where the transaction cannot reach the reminder
    ///     table they are written right after the commit instead
    /// </summary>
    public static ValueTask FlushRemindersAsync(MessageContext context, Saga? saga, bool isNew,
        CancellationToken cancellation)
    {
        // GH-6454 / GH-6470. The last thing before the actor's transaction commits: an interrupted or timed-out step
        // commits nothing
        checkStepBeforeCommit(context);

        if (saga is not IActorReminderSource source) return ValueTask.CompletedTask;

        var requests = source.TakeReminderRequests();

        // GH-6940. Taken either way, so a request never outlives the message that made it. A handler that completes its
        // actor sends none: there would be no actor for the reply to go to
        var outgoing = (saga as IActorRequestSource)?.TakeOutgoingRequests();
        var completed = saga.IsCompleted();
        if (completed && context.Envelope?.ActorReminderTick == null) return ValueTask.CompletedTask;

        if (context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors }) return ValueTask.CompletedTask;
        var type = actors.TypeFor(saga.GetType());
        var id = type?.IdOf(saga);
        if (type == null || id == null) return ValueTask.CompletedTask;

        if (completed) return claimForCompletionAsync(context, type, id, cancellation);

        return flushAsync(context, type, id, requests, outgoing, isNew, cancellation);
    }

    /// <summary>
    ///     GH-6258. As <see cref="FlushRemindersAsync" /> for an event-sourced actor, whose new instance does not exist
    ///     yet when a static <c>Start</c> created it: the identity comes from the saga id instead
    /// </summary>
    public static ValueTask FlushEventSourcedRemindersAsync<TActor>(MessageContext context, IEventStream<TActor> stream,
        TActor? actor, object actorId, bool isNew, CancellationToken cancellation) where TActor : EventSourcedSaga
    {
        // GH-6454 / GH-6470. As in FlushRemindersAsync: an interrupted or timed-out step commits none of its events
        checkStepBeforeCommit(context);

        var requests = (actor as IActorReminderSource)?.TakeReminderRequests();
        var outgoing = (actor as IActorRequestSource)?.TakeOutgoingRequests();
        var completed = isCompleted(stream, actor);
        if (completed && context.Envelope?.ActorReminderTick == null) return ValueTask.CompletedTask;

        if (context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors }) return ValueTask.CompletedTask;
        var type = actors.TypeFor(typeof(TActor));
        if (type == null) return ValueTask.CompletedTask;

        if (completed) return claimForCompletionAsync(context, type, ActorIdentity.IdToString(actorId), cancellation);

        return flushAsync(context, type, ActorIdentity.IdToString(actorId), requests, outgoing, isNew, cancellation);
    }

    // GH-6454. A long-running step interrupted by the application stopping or by a handover throws here, before the
    // actor's transaction commits, so the message's inbox row is not marked handled with it. The executor then hands the
    // message to the slot's next owner, whether the step's handler threw or returned quietly. GH-6470: a step that ran
    // past its handler's explicit timeout throws a TimeoutException here, which goes through the error policies
    private static void checkStepBeforeCommit(MessageContext context)
    {
        (context.Envelope?.ActorActivation as ActorActivation)?.CheckStepBeforeCommit();
    }

    // The actor completed on a delivered reminder. Completing deletes all of its reminders right after the commit, and
    // this deletes the delivered one in the transaction itself, if it is still at the occurrence that was delivered. Of two
    // nodes that own the slot at once and deliver the same reminder, only one can complete the actor on it. Where the
    // transaction cannot reach the reminder table there is nothing to check it against
    private static async ValueTask claimForCompletionAsync(MessageContext context, ActorType type, string id,
        CancellationToken cancellation)
    {
        var identity = type.IdentityFor(id, context.TenantId);
        if (context.Envelope?.ActorReminderTick is not { } delivered || delivered.ActorUri != identity ||
            purgedWhileRunning(context, identity)) return;

        if (context.Transaction is IActorReminderTransaction transaction)
        {
            await transaction.TryApplyActorReminderChangesAsync(
                [ActorReminderChange.Delete(identity, delivered.Name) with { IfStillDueAt = delivered.NextDue }],
                cancellation).ConfigureAwait(false);
        }
    }

    private static async ValueTask flushAsync(MessageContext context, ActorType type, string id,
        List<ActorReminderRequest>? requests, List<ActorOutgoingRequest>? outgoing, bool isNew,
        CancellationToken cancellation)
    {
        var identity = type.IdentityFor(id, context.TenantId);

        // GH-6412. The actor's tenant was purged while this message ran: nothing it changes about reminders is kept
        if (purgedWhileRunning(context, identity)) return;

        // GH-6410. Declared reminders, a delivered reminder's next occurrence and an interval or cron reminder the actor
        // asked for are all timed from the application's clock, which the slot judges them by
        var now = context.Runtime.DurabilitySettings.Clock.GetUtcNow();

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

        var delivered = context.Envelope?.ActorReminderTick;
        if (delivered != null && delivered.ActorUri != identity) delivered = null;

        if (delivered != null)
        {
            // GH-6948. Counted, and deleted once it reaches its Times or would next come due after its Until
            var next = delivered.AfterFiring(now);
            changes[delivered.Name] = next != null
                ? ActorReminderChange.Replace(next)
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

        // GH-6940. A reply to one of this actor's requests cancels that request's timeout in the same transaction as the
        // reply's change to the actor, so exactly one of the reply or the timeout is handled, for a reply in time
        if (context.Envelope is { } incoming && incoming.ActorId == identity && ActorRequests.IsReply(incoming))
        {
            // GH-7088. For a request made with a reply token, it is also remembered that the token was used
            var actors = (ActorRuntime)((WolverineRuntime)context.Runtime).Actors!;
            await ActorReplyTokens.AssertStillPendingAsync(actors, incoming, cancellation).ConfigureAwait(false);

            var answered = await ActorReplyTokens.ChangeForReplyAsync(actors,
                actors.SlotFor(type, identity, context.TenantId), identity, ActorRequests.RequestIdOf(incoming)!.Value, now,
                cancellation).ConfigureAwait(false);
            if (answered != null) changes.TryAdd(answered.Name, answered);
        }

        if (outgoing != null)
        {
            foreach (var request in outgoing)
            {
                // GH-7088. A token for a reply this actor could never handle would only fail once somebody used it
                if (request.ReplyType is { } replyType && !type.Handles(replyType))
                {
                    throw new InvalidActorException(
                        $"Actor type {type.Type.FullNameInCode()} made a request to be answered with {replyType.FullNameInCode()}, which it does not handle. Give it a handler method for {replyType.FullNameInCode()}");
                }

                var due = now.Add(request.Timeout);
                var prepared = request.Prepare(identity, due);

                // The timeout is a durable one-time reminder named for the request
                var name = ActorRequests.ReminderNameFor(request.Id);
                var timeout = new ActorReminderRequest(name, prepared.TimedOut, due, null, null)
                    .ToReminder(type, identity, context.TenantId, now);

                // GH-7088. The timeout holds the request, and the request holds its reply token, of which only the hash in
                // the request's id may be stored. A token has no character that JSON escapes
                if (prepared.Token is { } token)
                {
                    timeout = timeout with { Body = timeout.Body.Replace(token, "", StringComparison.Ordinal) };
                }

                changes[name] = ActorReminderChange.Replace(timeout);

                // Through the message's outbox, so it is sent only once the actor's transaction commits
                var options = new DeliveryOptions();
                ActorCallChain.Write(options.Headers, [identity]);
                options.Headers[EnvelopeConstants.ActorRequestIdKey] = request.Id.ToString();
                await context.SendAsync(prepared.Message, options).ConfigureAwait(false);
            }
        }

        if (changes.Count == 0) return;

        // Two nodes can own the slot for a short time, and each then delivers the reminder from its own memory. Whatever
        // this message makes of the reminder, its transaction commits only if the stored one is still at the occurrence
        // that was delivered, so one occurrence is handled once
        if (delivered != null)
        {
            changes[delivered.Name] = changes[delivered.Name] with { IfStillDueAt = delivered.NextDue };
        }

        var list = changes.Values.ToArray();
        var written = context.Transaction is IActorReminderTransaction transaction &&
                      await transaction.TryApplyActorReminderChangesAsync(list, cancellation).ConfigureAwait(false);

        // Written after the commit instead, when it is too late to refuse the message: what the actor itself asked for
        // under the reminder's name is then its latest word, and is written whatever is stored
        if (!written && delivered != null && requests?.Any(x => x.Name == delivered.Name) == true)
        {
            list = list.Select(x => x with { IfStillDueAt = null }).ToArray();
        }

        context.PendingActorReminders = new PendingActorReminders(identity, list, written);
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

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("// Keep the actor in memory for its next message, now that this one succeeded");
        writer.WriteLine(
            $"do! {typeof(ActorExecution).FSharpName()}.{nameof(ActorExecution.RetainAsync)}({_context!.FSharpUsage}, {_actor.FSharpUsage}, {_cancellation!.FSharpUsage}).AsTask()");
        Next?.GenerateFSharpCode(method, writer);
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

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("// Write the actor's reminder changes in the same transaction as the actor");
        writer.WriteLine(
            $"do! {typeof(ActorExecution).FSharpName()}.{nameof(ActorExecution.FlushRemindersAsync)}({_context!.FSharpUsage}, {_actor.FSharpUsage}, {(_isNew ? "true" : "false")}, {_cancellation!.FSharpUsage}).AsTask()");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     GH-6258. The event-sourced actor's twins of <see cref="FlushActorRemindersFrame" /> (before the commit) and
///     <see cref="RetainActorFrame" /> (last of all), which work from the stream and the saga id, because a new
///     event-sourced actor started by a static <c>Start</c> has no instance yet
/// </summary>
[FSharpEmit(Skip = true,
    Reason = "Only an event-sourced actor's chain uses it, and event-sourced saga chains refuse F# code generation in " +
             "7.0 (EventSourcedSagaGuardFrame), so F# never reaches it.")]
internal class EventSourcedActorFrame : AsyncFrame
{
    private readonly Type _actorType;
    private readonly Variable _stream;
    private readonly Variable _actor;
    private readonly Variable _actorId;
    private readonly bool _isNew;
    private readonly bool _flush;
    private Variable? _context;
    private Variable? _cancellation;

    private EventSourcedActorFrame(Type actorType, Variable stream, Variable actor, Variable actorId, bool isNew,
        bool flush)
    {
        _actorType = actorType;
        _stream = stream;
        _actor = actor;
        _actorId = actorId;
        _isNew = isNew;
        _flush = flush;
        uses.Add(stream);
        uses.Add(actor);
        uses.Add(actorId);
    }

    public static EventSourcedActorFrame Flush(Type actorType, Variable stream, Variable actor, Variable actorId,
        bool isNew) => new(actorType, stream, actor, actorId, isNew, true);

    public static EventSourcedActorFrame Retain(Type actorType, Variable stream, Variable actor, Variable actorId) =>
        new(actorType, stream, actor, actorId, false, false);

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(MessageContext));
        yield return _context;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var execution = typeof(ActorExecution).FullNameInCode();
        var actor = _actorType.FullNameInCode();

        if (_flush)
        {
            writer.WriteComment("Write the actor's reminder changes in the same transaction as its events");
            writer.Write(
                $"await {execution}.{nameof(ActorExecution.FlushEventSourcedRemindersAsync)}<{actor}>({_context!.Usage}, {_stream.Usage}, {_actor.Usage}, {_actorId.Usage}, {(_isNew ? "true" : "false")}, {_cancellation!.Usage}).ConfigureAwait(false);");
        }
        else
        {
            writer.WriteComment("Keep the actor's registry row and reminders up to date, now that this message succeeded");
            writer.Write(
                $"await {execution}.{nameof(ActorExecution.RetainEventSourcedAsync)}<{actor}>({_context!.Usage}, {_stream.Usage}, {_actor.Usage}, {_actorId.Usage}, {_cancellation!.Usage}).ConfigureAwait(false);");
        }

        Next?.GenerateCode(method, writer);
    }
}

/// <summary>
///     GH-6258 / C4. Runs just before an event-sourced actor's stream is fetched for writing, so the event store's write
///     cache can serve the actor from its slot's memory
/// </summary>
[FSharpEmit(Skip = true,
    Reason = "Only an event-sourced actor's chain uses it, and event-sourced saga chains refuse F# code generation in " +
             "7.0 (EventSourcedSagaGuardFrame), so F# never reaches it.")]
internal class EnterEventSourcedActorFrame : AsyncFrame
{
    private readonly Type _actorType;
    private readonly Variable _actorId;
    private Variable? _context;
    private Variable? _cancellation;

    public EnterEventSourcedActorFrame(Type actorType, Variable actorId)
    {
        _actorType = actorType;
        _actorId = actorId;
        uses.Add(actorId);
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
        writer.WriteComment("Let the event store's write cache serve this actor from the copy its slot keeps in memory");
        var execution = typeof(ActorExecution).FullNameInCode();
        var arguments = $"{_context!.Usage}, typeof({_actorType.FullNameInCode()}), {_actorId.Usage}";
        // Entered by the handler itself, not inside the awaited call: only then does the store's fetch see the scope
        writer.Write(
            $"{execution}.{nameof(ActorExecution.EnterEventSourced)}({arguments}, await {execution}.{nameof(ActorExecution.RebuildEventSourcedAsync)}({arguments}, {_cancellation!.Usage}).ConfigureAwait(false));");
        Next?.GenerateCode(method, writer);
    }
}
