using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;

namespace Wolverine.Actors;

/// <summary>
///     GH-6256. What a control asked of an actor came to. A control never reports success for something it did not do
/// </summary>
public enum ActorControlOutcome
{
    /// <summary>The control was put in the actor's mailbox, behind the messages already waiting there</summary>
    Accepted,

    /// <summary>No actor with this identity is registered</summary>
    NotFound,

    /// <summary>The actor has already completed, so there is nothing to do</summary>
    AlreadyCompleted,

    /// <summary>The identity does not name an actor type of this application</summary>
    UnknownActorType,

    /// <summary>The control cannot be applied to this actor. The message says why</summary>
    Refused
}

/// <summary>
///     GH-6256. The typed answer of an <see cref="IActorRegistry" /> control
/// </summary>
public sealed record ActorControlResult(Uri Actor, ActorControlOutcome Outcome, string Message);

/// <summary>
///     GH-6256. One actor as the registry and this node see it
/// </summary>
public sealed record ActorSnapshot(ActorRecord Record, int Slot, bool LoadedOnThisNode)
{
    public Uri Actor => new(Record.Uri);

    /// <summary>
    ///     GH-6337. The assigned node number of the node that owns the actor's slot, from the agent assignments persisted
    ///     with the nodes. Null when the slot is not assigned to any node right now, or when the host is not in
    ///     <see cref="DurabilityMode.Balanced" /> mode
    /// </summary>
    public int? OwningNodeNumber { get; init; }

    /// <summary>
    ///     GH-6942. How many messages wait in the actor's mailbox, when this node holds the actor (its slot is owned here
    ///     and the actor is active in it); null otherwise. Use <see cref="IActorRegistry.DeepestMailboxesAsync" /> to look
    ///     across every node
    /// </summary>
    public int? MailboxDepth { get; init; }

    /// <summary>GH-6943. Whether the actor is parked by its failure budget or a full mailbox, from its registry row</summary>
    public bool IsParked => Record.IsParked;
}

/// <summary>
///     GH-6942. One actor's mailbox depth, as <see cref="IActorRegistry.DeepestMailboxesAsync" /> reports it
/// </summary>
/// <param name="Actor">The actor's identity</param>
/// <param name="Depth">How many messages wait in its mailbox</param>
/// <param name="Slot">The slot it is in</param>
/// <param name="NodeNumber">The assigned number of the node that holds it</param>
public sealed record ActorMailboxDepth(string Actor, int Depth, int Slot, int NodeNumber);

/// <summary>
///     GH-6427. A page of registry rows as <see cref="ActorSnapshot" />s, each with its slot and the node that owns it,
///     and how many match in all
/// </summary>
public sealed record ActorSnapshotPage(IReadOnlyList<ActorSnapshot> Actors, long TotalCount, int PageNumber, int PageSize);

/// <summary>
///     GH-6427. How many registered actors with one status are placed in slots owned by one node
/// </summary>
/// <param name="OwningNodeNumber">
///     The assigned node number of the owning node, or null for the actors in slots no node owns right now, and for every
///     actor outside <see cref="DurabilityMode.Balanced" /> mode
/// </param>
public sealed record ActorNodeCount(int? OwningNodeNumber, ActorStatus Status, long Count);

/// <summary>
///     GH-6337. Asks the node that owns an actor's slot for the progress of the actor's long-running step. Sent by
///     <see cref="IActorRegistry.ProgressAsync" />; not meant to be used directly
/// </summary>
public record QueryActorProgress(string ActorUri) : IAgentCommand
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        var progress = runtime is WolverineRuntime { Actors: ActorRuntime actors } ? actors.LocalProgressOf(ActorUri) : null;
        return Task.FromResult<AgentCommands>([new ActorProgressReport(ActorUri, progress)]);
    }
}

/// <summary>
///     GH-6337. The answer to <see cref="QueryActorProgress" />
/// </summary>
public record ActorProgressReport(string ActorUri, ActorProgress? Progress) : IAgentCommand
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken) =>
        Task.FromResult(AgentCommands.Empty);
}

/// <summary>
///     GH-6256. The runtime API for actor instances: start, find, query, stop and passivate them. Registered as a
///     singleton when actors are turned on with <c>opts.UseActors()</c>.
/// </summary>
public interface IActorRegistry
{
    /// <summary>
    ///     Start an actor by sending it its starting message, through the actor's own slot so its creation is ordered
    ///     with any messages already on their way to it. Returns the new actor's identity
    /// </summary>
    Task<Uri> StartAsync(object startMessage, DeliveryOptions? options = null, CancellationToken token = default);

    /// <summary>
    ///     One actor, or null when no actor with this identity is registered
    /// </summary>
    Task<ActorSnapshot?> FindAsync(Uri actor, CancellationToken token = default);

    /// <summary>
    ///     Registered actors by alias, tenant, status and id prefix, a page at a time, in the query's order
    /// </summary>
    Task<ActorPage> QueryAsync(ActorQuery query, CancellationToken token = default);

    /// <summary>
    ///     GH-6427. The same page as <see cref="QueryAsync" />, as <see cref="ActorSnapshot" />s with each actor's slot
    ///     and owning node. The node assignments are read once for the page. <see cref="ActorSnapshot.LoadedOnThisNode" />
    ///     is still only what the answering node has in memory. The default asks <see cref="FindAsync" /> once per row
    /// </summary>
    async Task<ActorSnapshotPage> QuerySnapshotsAsync(ActorQuery query, CancellationToken token = default)
    {
        var page = await QueryAsync(query, token).ConfigureAwait(false);
        var snapshots = new List<ActorSnapshot>(page.Actors.Count);
        foreach (var record in page.Actors)
        {
            var snapshot = await FindAsync(new Uri(record.Uri), token).ConfigureAwait(false);
            snapshots.Add(snapshot ?? new ActorSnapshot(record, -1, false));
        }

        return new ActorSnapshotPage(snapshots, page.TotalCount, page.PageNumber, page.PageSize);
    }

    /// <summary>
    ///     GH-6427. How many registered actors there are of each actor type and status, Paused and Completed included, for
    ///     one tenant or, by default, for every tenant summed. Combinations with no actors are left out
    /// </summary>
    Task<IReadOnlyList<ActorCount>> CountAsync(string? tenantId = null, CancellationToken token = default) =>
        throw new NotSupportedException($"{GetType().FullNameInCode()} cannot count actors");

    /// <summary>
    ///     GH-6427. How many registered actors of this application's actor types there are in each slot, by actor type and
    ///     status, with the slot's topology and owning node, for one tenant or, by default, for every tenant summed. Slots
    ///     with no actors are left out, and so are rows of actor types this application no longer has
    /// </summary>
    Task<IReadOnlyList<ActorSlotCount>> CountBySlotAsync(string? tenantId = null, CancellationToken token = default) =>
        throw new NotSupportedException($"{GetType().FullNameInCode()} cannot count actors by slot");

    /// <summary>
    ///     GH-6427. <see cref="CountBySlotAsync" /> summed by owning node and status: which node is carrying the most
    ///     actors
    /// </summary>
    async Task<IReadOnlyList<ActorNodeCount>> CountByNodeAsync(string? tenantId = null, CancellationToken token = default)
    {
        var slots = await CountBySlotAsync(tenantId, token).ConfigureAwait(false);
        return slots.GroupBy(x => (x.OwningNodeNumber, x.Status))
            .Select(g => new ActorNodeCount(g.Key.OwningNodeNumber, g.Key.Status, g.Sum(x => x.Count)))
            .OrderBy(x => x.OwningNodeNumber ?? int.MaxValue)
            .ThenBy(x => x.Status)
            .ToList();
    }

    /// <summary>
    ///     Stop an actor: a stop message goes into the actor's own mailbox, so it runs after the messages already waiting
    ///     and the actor never stops halfway through its own work. The actor's state is completed as
    ///     <c>MarkCompleted()</c> would, and it is dropped from memory and from the registry
    /// </summary>
    Task<ActorControlResult> StopAsync(Uri actor, CancellationToken token = default);

    /// <summary>
    ///     Drop an actor from memory now. It stays registered, and its next message or reminder loads it again
    /// </summary>
    Task<ActorControlResult> PassivateAsync(Uri actor, CancellationToken token = default);

    /// <summary>
    ///     Forget every actor of a tenant: its registry rows and reminders, and the copies every node keeps in memory,
    ///     with their in-memory reminders. Its state is left to the tenant's own storage, so a message that reaches a
    ///     purged actor later loads it from that storage and registers it again
    /// </summary>
    Task<int> PurgeTenantAsync(string tenantId, CancellationToken token = default);

    /// <summary>
    ///     GH-6257. The durable reminders of one actor, by name
    /// </summary>
    Task<IReadOnlyList<ActorReminder>> RemindersAsync(Uri actor, CancellationToken token = default);

    /// <summary>
    ///     GH-6941. The last saved state of one actor, read from its storage on this node without going through its
    ///     mailbox, or null when no state is stored for it. The answer is a copy of its own: it is never the actor its slot
    ///     holds in memory, changing it changes nothing, and reading it neither loads the actor into memory nor registers
    ///     it. It is behind the actor by at most the message the actor is handling right now. An event-sourced actor has
    ///     no saved state to read: read its stream from the event store instead
    /// </summary>
    /// <param name="id">The actor's identity, as its messages carry it</param>
    /// <param name="tenantId">The tenant the actor belongs to, if any</param>
    /// <remarks>
    ///     A default interface member (decision 0.2, 12/27), so a hand-written registry or a test fake that predates it
    ///     still compiles. It throws <see cref="NotSupportedException" /> unless the registry implements it, as
    ///     Wolverine's own registry does
    /// </remarks>
    Task<TActor?> StateAsync<TActor>(object id, string? tenantId = null, CancellationToken token = default)
        where TActor : Saga =>
        throw new NotSupportedException($"{GetType().FullNameInCode()} cannot read an actor's saved state");

    /// <summary>
    ///     GH-6259. Cancel the actor's running long-running step (<see cref="ActorStep.Cancellation" />), outside its
    ///     mailbox, because a message would queue behind the step it is trying to stop. Asks every node when the step does
    ///     not run on this one, and answers once the node that runs it has cancelled it (GH-6412): Refused when no node
    ///     runs a step for the actor
    /// </summary>
    Task<ActorControlResult> CancelStepAsync(Uri actor, CancellationToken token = default);

    /// <summary>
    ///     GH-6259. The latest progress of the actor's long-running step, when this node owns its slot and it ran one.
    ///     The cheap local read; <see cref="ProgressAsync" /> asks the node that owns the slot
    /// </summary>
    ActorProgress? ProgressOf(Uri actor);

    /// <summary>
    ///     GH-6337. The latest progress of the actor's long-running step from any node: answered here when this node owns
    ///     the actor's slot, and otherwise by asking the node that owns it. Null when the actor never ran a step on that
    ///     node, its slot is not assigned right now, or the owning node could not be reached
    /// </summary>
    Task<ActorProgress?> ProgressAsync(Uri actor, CancellationToken token = default) =>
        Task.FromResult(ProgressOf(actor));

    /// <summary>
    ///     GH-6348. Cancel one of the actor's reminders, leaving the actor and its other reminders alone. Goes through the
    ///     actor's own mailbox like <see cref="StopAsync" />, so it is ordered with the actor's own
    ///     <c>ScheduleReminder()</c> and <c>CancelReminder()</c> calls. A reminder declared with <c>[ActorReminder]</c> is
    ///     only written when the actor is created, so cancelling it turns it off for this actor for good
    /// </summary>
    Task<ActorControlResult> CancelReminderAsync(Uri actor, string name, CancellationToken token = default) =>
        Task.FromResult(new ActorControlResult(actor, ActorControlOutcome.Refused,
            $"{GetType().FullNameInCode()} does not support reminder controls"));

    /// <summary>
    ///     GH-6348. Move one of the actor's reminders so it is next due at <paramref name="nextDue" />. A recurring
    ///     reminder keeps its interval or cron schedule, which carries on from that occurrence. Through the actor's own
    ///     mailbox, like <see cref="CancelReminderAsync" />
    /// </summary>
    Task<ActorControlResult> RescheduleReminderAsync(Uri actor, string name, DateTimeOffset nextDue,
        CancellationToken token = default) =>
        Task.FromResult(new ActorControlResult(actor, ActorControlOutcome.Refused,
            $"{GetType().FullNameInCode()} does not support reminder controls"));

    /// <summary>
    ///     GH-6348. Fire one of the actor's reminders now: its next due becomes now, and a recurring reminder keeps its
    ///     interval or cron schedule, carrying on from this occurrence. Through the actor's own mailbox, like
    ///     <see cref="CancelReminderAsync" />
    /// </summary>
    Task<ActorControlResult> FireReminderNowAsync(Uri actor, string name, CancellationToken token = default) =>
        Task.FromResult(new ActorControlResult(actor, ActorControlOutcome.Refused,
            $"{GetType().FullNameInCode()} does not support reminder controls"));

    /// <summary>
    ///     GH-6339. Hold one actor still: its mailbox is not dispatched and its messages wait in order, its reminders
    ///     wait and fire once on resume, and a message or long-running step already running is not interrupted
    ///     (<see cref="CancelStepAsync" /> stops a step). Recorded on the actor's registry row as
    ///     <see cref="ActorStatus.Paused" />, so the slot's next owner holds it too after a handover or a restart. Refused
    ///     for an actor type declared with <c>[Actor(..., Pausable = false)]</c>. GH-6405: in effect on the node that owns
    ///     the actor's slot before it answers, so a message sent after it is held
    /// </summary>
    Task<ActorControlResult> PauseAsync(Uri actor, string reason, CancellationToken token = default) =>
        Task.FromResult(new ActorControlResult(actor, ActorControlOutcome.Refused,
            $"{GetType().FullNameInCode()} does not support pausing actors"));

    /// <summary>
    ///     GH-6339. Let a paused actor go again: it handles the messages it held, in order, and any reminder that came
    ///     due while it was paused fires once. Like <see cref="PauseAsync" />, in effect on the node that owns the actor's
    ///     slot before it answers
    /// </summary>
    Task<ActorControlResult> ResumeAsync(Uri actor, CancellationToken token = default) =>
        Task.FromResult(new ActorControlResult(actor, ActorControlOutcome.Refused,
            $"{GetType().FullNameInCode()} does not support pausing actors"));

    /// <summary>
    ///     GH-6942. The deepest actor mailboxes across the cluster, deepest first: this node's, and every other live
    ///     node's, asked as the other cross-node controls are. A node that cannot be reached is left out. A default
    ///     interface member (decision 0.2) that throws <see cref="NotSupportedException" /> unless the registry implements
    ///     it, as Wolverine's own does
    /// </summary>
    /// <param name="count">How many to answer with</param>
    Task<IReadOnlyList<ActorMailboxDepth>> DeepestMailboxesAsync(int count = 10, CancellationToken token = default) =>
        throw new NotSupportedException($"{GetType().FullNameInCode()} cannot report mailbox depths");

    /// <summary>
    ///     GH-7088. Answer an actor's pending request from outside a Wolverine handler, such as an HTTP endpoint or a
    ///     webhook, with the reply token the actor handed out
    ///     (<see cref="Actor.Request{TRequest, TReply}(Func{string, TRequest}, TimeSpan)" />). The reply goes through the
    ///     actor's mailbox, on whichever node owns it, to the handler a Wolverine handler's reply would reach, and cancels
    ///     the request's timeout with the change it makes to the actor. Answers once that was saved, or with the reason the
    ///     token was refused. When this throws, the token has not been used, except after an
    ///     <see cref="ActorAskTimeoutException" />, when the reply may have been handled after all: give it again, and
    ///     <see cref="ActorReplyOutcome.AlreadyAnswered" /> says that it was. A default interface member (decision 0.2)
    ///     that throws <see cref="NotSupportedException" /> unless the registry implements it, as Wolverine's own does
    /// </summary>
    /// <param name="replyToken">The token, as it came in. Any text is safe to pass</param>
    /// <param name="reply">The reply, of the type the request was made for</param>
    /// <param name="timeout">
    ///     How long to wait for the actor to handle the reply. <see cref="ActorOptions.DefaultAskTimeout" /> when null
    /// </param>
    /// <param name="token">Stops the waiting</param>
    /// <exception cref="ActorAskTimeoutException">The actor did not get to the reply in time</exception>
    /// <exception cref="ActorAskRefusedException">The actor is paused or parked</exception>
    /// <exception cref="ActorAskFailedException">The actor's handler failed on the reply</exception>
    Task<ActorReplyResult> ReplyToRequestAsync(string replyToken, object reply, TimeSpan? timeout = null,
        CancellationToken token = default) =>
        throw new NotSupportedException($"{GetType().FullNameInCode()} cannot reply to an actor's request");
}

/// <summary>GH-6942. Asks another node for its deepest actor mailboxes. Not meant to be used directly</summary>
public record QueryDeepestActorMailboxes(int Count) : IAgentCommand
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        var depths = runtime is WolverineRuntime { Actors: ActorRuntime actors } ? actors.DeepestMailboxesLocally(Count) : [];
        return Task.FromResult<AgentCommands>([new DeepestActorMailboxes(depths.ToArray())]);
    }
}

/// <summary>GH-6942. The answer to <see cref="QueryDeepestActorMailboxes" /></summary>
public record DeepestActorMailboxes(ActorMailboxDepth[] Depths) : IAgentCommand
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken) =>
        Task.FromResult(AgentCommands.Empty);
}

/// <summary>
///     GH-6339. Was sent to every node by <see cref="IActorRegistry.PauseAsync" /> without waiting for it to be applied.
///     Since GH-6405 the pause goes to the owning node as <see cref="ApplyActorPause" /> instead; this is still handled,
///     for a node on an earlier 7.0 release candidate
/// </summary>
public record PauseActor(string ActorUri, string Reason);

/// <summary>
///     GH-6339. Was sent to every node by <see cref="IActorRegistry.ResumeAsync" />. Since GH-6405 see
///     <see cref="ApplyActorPause" />; this is still handled, for a node on an earlier 7.0 release candidate
/// </summary>
public record ResumeActor(string ActorUri);

/// <summary>
///     GH-6405. Asks another node to pause or resume an actor if it owns the actor's slot, and answers with
///     <see cref="ActorPauseApplied" /> once it has, so <see cref="IActorRegistry.PauseAsync" /> and
///     <see cref="IActorRegistry.ResumeAsync" /> answer only after the pause or resume took effect. Not meant to be
///     used directly
/// </summary>
public record ApplyActorPause(string ActorUri, bool Paused, string? Reason) : IAgentCommand
{
    public async Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        var owned = false;
        if (runtime is WolverineRuntime { Actors: ActorRuntime actors })
        {
            owned = Paused
                ? actors.PauseLocally(ActorUri, Reason)
                : await actors.ResumeLocallyAsync(ActorUri, cancellationToken).ConfigureAwait(false);
        }

        return [new ActorPauseApplied(ActorUri, Paused, owned)];
    }
}

/// <summary>
///     GH-6405. The answer to <see cref="ApplyActorPause" />: whether the answering node owns the actor's slot, and so
///     applied it
/// </summary>
public record ActorPauseApplied(string ActorUri, bool Paused, bool OwnsSlot) : IAgentCommand
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken) =>
        Task.FromResult(AgentCommands.Empty);
}

/// <summary>
///     GH-7125. Asks another node to wait until the parking of an actor that it is still writing to the registry row is
///     written, and answers with <see cref="ActorParkingAwaited" />. Asked by <see cref="IActorRegistry.ResumeAsync" />
///     before it refuses an actor whose row does not say paused. Not meant to be used directly
/// </summary>
public record AwaitActorParking(string ActorUri) : IAgentCommand
{
    public async Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        if (runtime is WolverineRuntime { Actors: ActorRuntime actors })
        {
            await actors.ParkRecordedAsync(ActorUri, cancellationToken).ConfigureAwait(false);
        }

        return [new ActorParkingAwaited(ActorUri)];
    }
}

/// <summary>
///     GH-7125. The answer to <see cref="AwaitActorParking" />: any parking of the actor this node was writing is written
/// </summary>
public record ActorParkingAwaited(string ActorUri) : IAgentCommand
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken) =>
        Task.FromResult(AgentCommands.Empty);
}

/// <summary>
///     GH-6348. What <see cref="ControlActorReminder" /> does to a reminder
/// </summary>
public enum ActorReminderControl
{
    Cancel,
    Reschedule,
    FireNow
}

/// <summary>
///     GH-6348. Put in an actor's mailbox by <see cref="IActorRegistry.CancelReminderAsync" />,
///     <see cref="IActorRegistry.RescheduleReminderAsync" /> and <see cref="IActorRegistry.FireReminderNowAsync" />
/// </summary>
public record ControlActorReminder(string ActorUri, string Name, ActorReminderControl Control, DateTimeOffset? NextDue);

/// <summary>
///     GH-6256. Put in an actor's mailbox by <see cref="IActorRegistry.StopAsync" />
/// </summary>
public record StopActor(string ActorUri);

/// <summary>
///     GH-6256. Put in an actor's mailbox by <see cref="IActorRegistry.PassivateAsync" />
/// </summary>
public record PassivateActor(string ActorUri);

/// <summary>
///     GH-6259. Was sent to every node by <see cref="IActorRegistry.CancelStepAsync" /> when the actor's slot is elsewhere,
///     without waiting for it to be applied. Since GH-6412 see <see cref="ApplyActorStepCancel" />; this is still
///     handled, for a node on an earlier 7.0 release candidate
/// </summary>
public record CancelActorStep(string ActorUri);

/// <summary>
///     GH-6333. Was sent to every node by <see cref="IActorRegistry.PurgeTenantAsync" /> without waiting for it to be
///     applied. Since GH-6412 see <see cref="ApplyActorTenantPurge" />; this is still handled, for a node on an earlier
///     7.0 release candidate
/// </summary>
public record PurgeActorTenant(string TenantId);

/// <summary>
///     GH-6412. Asks another node to cancel an actor's running long-running step if it runs there, and answers with
///     <see cref="ActorStepCancelApplied" /> once it has, so <see cref="IActorRegistry.CancelStepAsync" /> answers only
///     after the step's cancellation was requested. Not meant to be used directly
/// </summary>
public record ApplyActorStepCancel(string ActorUri) : IAgentCommand
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        var cancelled = runtime is WolverineRuntime { Actors: ActorRuntime actors } && actors.CancelStepLocally(ActorUri);
        return Task.FromResult<AgentCommands>([new ActorStepCancelApplied(ActorUri, cancelled)]);
    }
}

/// <summary>
///     GH-6412. The answer to <see cref="ApplyActorStepCancel" />: whether the answering node was running the step, and
///     so cancelled it
/// </summary>
public record ActorStepCancelApplied(string ActorUri, bool Cancelled) : IAgentCommand
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken) =>
        Task.FromResult(AgentCommands.Empty);
}

/// <summary>
///     GH-6412. Asks another node to drop its copies of a purged tenant's actors and the reminders its slots hold in
///     memory for them, and answers with <see cref="ActorTenantPurgeApplied" /> once it has, so
///     <see cref="IActorRegistry.PurgeTenantAsync" /> answers only after no node can deliver the tenant's reminders any
///     more. Not meant to be used directly
/// </summary>
public record ApplyActorTenantPurge(string TenantId) : IAgentCommand
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        var evicted = runtime is WolverineRuntime { Actors: ActorRuntime actors } ? actors.EvictTenantLocally(TenantId) : 0;
        return Task.FromResult<AgentCommands>([new ActorTenantPurgeApplied(TenantId, evicted)]);
    }
}

/// <summary>
///     GH-6412. The answer to <see cref="ApplyActorTenantPurge" />: how many of the tenant's actors the answering node
///     dropped from memory
/// </summary>
public record ActorTenantPurgeApplied(string TenantId, int Evicted) : IAgentCommand
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken) =>
        Task.FromResult(AgentCommands.Empty);
}

internal sealed class ActorRegistry : IActorRegistry
{
    private readonly IWolverineRuntime _runtime;

    public ActorRegistry(IWolverineRuntime runtime)
    {
        _runtime = runtime;
    }

    private ActorRuntime actors => ((_runtime as WolverineRuntime)?.Actors as ActorRuntime)
                                   ?? throw new InvalidOperationException("Actors are not turned on");

    public async Task<Uri> StartAsync(object startMessage, DeliveryOptions? options = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(startMessage);

        var types = actors.TypesHandling(startMessage.GetType());
        if (types.Length != 1)
        {
            throw new InvalidActorException(
                $"{startMessage.GetType().FullNameInCode()} is handled by {types.Length} actor types; StartAsync() needs a message that one actor type handles");
        }

        var type = types[0];
        var id = type.IdFor(startMessage, options?.SagaId) ?? throw new InvalidActorException(
            $"{startMessage.GetType().FullNameInCode()} does not carry the id of the actor it starts, so its slot cannot be known");

        var bus = new MessageBus(_runtime);
        await bus.SendAsync(startMessage, options);

        return new Uri(type.IdentityFor(id, options?.TenantId));
    }

    public async Task<TActor?> StateAsync<TActor>(object id, string? tenantId = null, CancellationToken token = default)
        where TActor : Saga
    {
        ArgumentNullException.ThrowIfNull(id);

        var type = actors.TypeFor(typeof(TActor)) ?? throw new InvalidActorException(
            $"{typeof(TActor).FullNameInCode()} is not an actor type of this application");

        if (typeof(TActor).IsAssignableTo(typeof(EventSourcedActor)))
        {
            throw new InvalidActorException(
                $"{typeof(TActor).FullNameInCode()} is an event-sourced actor, whose state is its event stream. Read the stream from the event store instead of StateAsync()");
        }

        var persistence = type.Persistence ?? throw new InvalidActorException(
            $"The storage of {typeof(TActor).FullNameInCode()} cannot read an actor's saved state");

        // An identity given as text, such as one taken from a URL, is read as the actor type's own identity type
        var typedId = id is string text ? type.ParseId(text) ?? id : id;

        // A read of its own: a fresh copy from storage, never the copy the actor's slot holds in memory
        return await persistence.LoadActorAsync(_runtime, typeof(TActor), typedId, tenantId, token).ConfigureAwait(false)
            as TActor;
    }

    public async Task<ActorSnapshot?> FindAsync(Uri actor, CancellationToken token = default)
    {
        var identity = actor.ToString();
        var record = await actors.Store.FindAsync(identity, token);
        if (record == null) return null;

        return await snapshotOfAsync(record, token);
    }

    private async Task<ActorSnapshot> snapshotOfAsync(ActorRecord record, CancellationToken token)
    {
        var slot = -1;
        var loaded = false;
        WolverineNode? owner = null;
        if (actors.TryResolve(record.Uri, out var type, out _, out var tenant))
        {
            var actorSlot = actors.SlotFor(type, record.Uri, tenant);
            slot = actorSlot.Index;
            loaded = actorSlot.TryFind(record.Uri, out var activation) && activation.IsLoaded;
            owner = await ownerOfAsync(actorSlot, token);
        }

        int? depth = null;
        if (actors.TryResolve(record.Uri, out var resolved, out _, out var resolvedTenant))
        {
            var held = actors.SlotFor(resolved, record.Uri, resolvedTenant);
            if (held.IsOwned && held.TryFind(record.Uri, out var activation)) depth = activation.QueueCount;
        }

        return new ActorSnapshot(record, slot, loaded) { OwningNodeNumber = owner?.AssignedNodeNumber, MailboxDepth = depth };
    }

    /// <summary>
    ///     GH-6337. The node that owns a slot in Balanced mode: the one whose persisted agent assignments include the
    ///     slot's exclusive listener. Null in any other mode, or while the slot is unassigned
    /// </summary>
    private async Task<WolverineNode?> ownerOfAsync(ActorSlot slot, CancellationToken token)
    {
        var nodes = await loadNodesIfBalancedAsync(token);
        return nodes == null ? null : ownerAmong(nodes, slot);
    }

    /// <summary>
    ///     GH-6427. Every node with its persisted agent assignments, read once, or null outside Balanced mode, where no
    ///     node owns a slot by assignment
    /// </summary>
    private async Task<IReadOnlyList<WolverineNode>?> loadNodesIfBalancedAsync(CancellationToken token)
    {
        if (_runtime is not WolverineRuntime wolverine || wolverine.Options.Durability.Mode != DurabilityMode.Balanced)
        {
            return null;
        }

        return await wolverine.Storage.Nodes.LoadAllNodesAsync(token);
    }

    // GH-6337 / GH-6427. A live node first, then the most recent health check, when the assignments name more than one
    private WolverineNode? ownerAmong(IReadOnlyList<WolverineNode> nodes, ActorSlot slot)
    {
        var agent = ExclusiveListenerAgent.AgentUriFor(slot.External);
        var staleTime = _runtime.DurabilitySettings.Clock.GetUtcNow().Subtract(_runtime.Options.Durability.StaleNodeTimeout);

        return nodes.Where(x => x.ActiveAgents.Contains(agent))
            .OrderByDescending(x => x.LastHealthCheck >= staleTime)
            .ThenByDescending(x => x.LastHealthCheck)
            .FirstOrDefault();
    }

    public Task<ActorPage> QueryAsync(ActorQuery query, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        return actors.Store.QueryAsync(query, token);
    }

    public async Task<ActorSnapshotPage> QuerySnapshotsAsync(ActorQuery query, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        var page = await actors.Store.QueryAsync(query, token);

        // Once for the page, not once per row
        var nodes = page.Actors.Count == 0 ? null : await loadNodesIfBalancedAsync(token);

        var snapshots = new List<ActorSnapshot>(page.Actors.Count);
        foreach (var record in page.Actors)
        {
            if (!actors.TryResolve(record.Uri, out var type, out _, out var tenant))
            {
                snapshots.Add(new ActorSnapshot(record, -1, false));
                continue;
            }

            var slot = actors.SlotFor(type, record.Uri, tenant);
            var loaded = slot.TryFind(record.Uri, out var activation) && activation.IsLoaded;
            var owner = nodes == null ? null : ownerAmong(nodes, slot);
            snapshots.Add(new ActorSnapshot(record, slot.Index, loaded) { OwningNodeNumber = owner?.AssignedNodeNumber });
        }

        return new ActorSnapshotPage(snapshots, page.TotalCount, page.PageNumber, page.PageSize);
    }

    public Task<IReadOnlyList<ActorCount>> CountAsync(string? tenantId = null, CancellationToken token = default) =>
        actors.Store.CountAsync(tenantId, token);

    public async Task<IReadOnlyList<ActorSlotCount>> CountBySlotAsync(string? tenantId = null,
        CancellationToken token = default)
    {
        var nodes = await loadNodesIfBalancedAsync(token);
        var counts = new List<ActorSlotCount>();

        // One grouped query per topology, since each places actors by its own slot count
        foreach (var group in actors.Types.GroupBy(x => x.Topology))
        {
            var topology = group.Key;
            var aliases = group.Select(x => x.Alias).ToArray();
            var rows = await actors.Store.CountBySlotAsync(aliases, topology.Slots.Length, tenantId, token);

            foreach (var row in rows)
            {
                var slot = row.Slot >= 0 && row.Slot < topology.Slots.Length ? topology.Slots[row.Slot] : null;
                counts.Add(row with
                {
                    Topology = topology.Name,
                    OwningNodeNumber = slot == null || nodes == null ? null : ownerAmong(nodes, slot)?.AssignedNodeNumber
                });
            }
        }

        return counts;
    }

    public Task<ActorControlResult> StopAsync(Uri actor, CancellationToken token = default)
    {
        return controlAsync(actor, a => new StopActor(a), "stop", true, token);
    }

    public Task<ActorControlResult> PassivateAsync(Uri actor, CancellationToken token = default)
    {
        return controlAsync(actor, a => new PassivateActor(a), "passivate", false, token);
    }

    private async Task<ActorControlResult> controlAsync(Uri actor, Func<string, object> control, string verb,
        bool completesState, CancellationToken token)
    {
        var identity = actor.ToString();
        if (!actors.TryResolve(identity, out var type, out _, out var tenant))
        {
            return new ActorControlResult(actor, ActorControlOutcome.UnknownActorType,
                $"{identity} does not name an actor type of this application");
        }

        var record = await actors.Store.FindAsync(identity, token);
        if (record == null && actors.Store.Enabled)
        {
            return new ActorControlResult(actor, ActorControlOutcome.NotFound, $"No actor {identity} is registered");
        }

        if (record?.Status == ActorStatus.Completed)
        {
            return new ActorControlResult(actor, ActorControlOutcome.AlreadyCompleted, $"Actor {identity} has already completed");
        }

        // GH-6336. A tenant's actor is completed where its tenant's sagas are kept. Refused only for a saga storage that
        // says it cannot
        if (completesState && tenant != null &&
            !_runtime.SagaStorage.SupportsSagaCompletion(type.Type.FullNameInCode(), tenant))
        {
            return new ActorControlResult(actor, ActorControlOutcome.Refused,
                $"Actor {identity} belongs to tenant {tenant}, and its saga storage cannot complete a tenant's saga from outside its handlers. Have the actor call MarkCompleted() instead");
        }

        var slot = actors.SlotFor(type, identity, tenant);
        var options = new DeliveryOptions
        {
            GroupId = type.PlacementKeyFor(identity, tenant),
            TenantId = tenant
        };
        options.Headers[EnvelopeConstants.ActorIdKey] = identity;

        // Straight to the slot's companion queue when this node owns the slot, as global partitioning's local shortcut
        // does, and through the slot's sharded endpoint when another node does
        var destination = slot.IsOwned ? slot.Companion.Uri : slot.External.Uri;
        await new MessageBus(_runtime).EndpointFor(destination).SendAsync(control(identity), options);

        _runtime.Logger.LogInformation("Asked actor {Actor} to {Verb}", identity, verb);
        return new ActorControlResult(actor, ActorControlOutcome.Accepted,
            $"Asked actor {identity} to {verb}, behind the messages already in its mailbox");
    }

    // GH-6333 / GH-6412 / GH-6416. The same purge a tenant deregistration runs on each node
    public Task<int> PurgeTenantAsync(string tenantId, CancellationToken token = default) =>
        actors.PurgeTenantAsync(tenantId, token);

    public async Task<IReadOnlyList<ActorReminder>> RemindersAsync(Uri actor, CancellationToken token = default)
    {
        var reminders = await actors.Store.RemindersForAsync(actor.ToString(), token);

        // GH-7088. The marker of a request answered with its token is not a reminder: it never fires
        return reminders.Any(ActorReplyTokens.IsAnsweredMarker)
            ? reminders.Where(x => !ActorReplyTokens.IsAnsweredMarker(x)).ToArray()
            : reminders;
    }

    public async Task<ActorReplyResult> ReplyToRequestAsync(string replyToken, object reply, TimeSpan? timeout = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(replyToken);
        ArgumentNullException.ThrowIfNull(reply);

        if (!ActorReplyToken.TryRead(replyToken, out var read) ||
            !actors.TryResolve(read.Actor, out var type, out var id, out var tenant))
        {
            return ActorReplyTokens.Result(ActorReplyOutcome.UnknownToken);
        }

        // Turned away here with one read, without waking up the actor. The actor's mailbox asks again right before the
        // reply runs
        var refusal = await ActorReplyTokens.RefusalOfAsync(actors, read.Actor, read.RequestId, read.ExpiresAt, token);
        if (refusal is { } outcome) return ActorReplyTokens.Result(outcome);

        if (!read.Takes(reply.GetType())) return ActorReplyTokens.Result(ActorReplyOutcome.WrongReplyType);

        return await ActorAskExtensions.ReplyAsync(actors, read, type, id, tenant, reply, timeout, token);
    }

    public async Task<ActorControlResult> PauseAsync(Uri actor, string reason, CancellationToken token = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(reason);

        var identity = actor.ToString();
        if (!actors.TryResolve(identity, out var type, out _, out _))
        {
            return new ActorControlResult(actor, ActorControlOutcome.UnknownActorType,
                $"{identity} does not name an actor type of this application");
        }

        if (!type.Pausable)
        {
            return new ActorControlResult(actor, ActorControlOutcome.Refused,
                $"Actor type {type.Type.FullNameInCode()} is declared with [Actor(..., Pausable = false)]");
        }

        if (!actors.Store.Enabled)
        {
            return new ActorControlResult(actor, ActorControlOutcome.Refused,
                "Pausing an actor needs the actor registry of a message store, which this application has none of");
        }

        var record = await actors.Store.FindAsync(identity, token);
        if (record == null) return new ActorControlResult(actor, ActorControlOutcome.NotFound, $"No actor {identity} is registered");
        if (record.Status == ActorStatus.Completed)
        {
            return new ActorControlResult(actor, ActorControlOutcome.AlreadyCompleted, $"Actor {identity} has already completed");
        }

        // The registry row first, so a slot that starts on another node from now on holds the actor too
        if (!await actors.Store.PauseAsync(identity, reason, actors.Clock.GetUtcNow(), token))
        {
            return new ActorControlResult(actor, ActorControlOutcome.NotFound, $"No actor {identity} is registered");
        }

        var unreached = await applyOnOwnerAsync(identity, true, reason, token);

        _runtime.Logger.LogInformation("Paused actor {Actor}: {Reason}", identity, reason);
        return new ActorControlResult(actor, ActorControlOutcome.Accepted, $"Paused actor {identity}{unreached}");
    }

    public async Task<ActorControlResult> ResumeAsync(Uri actor, CancellationToken token = default)
    {
        var identity = actor.ToString();
        if (!actors.TryResolve(identity, out _, out _, out _))
        {
            return new ActorControlResult(actor, ActorControlOutcome.UnknownActorType,
                $"{identity} does not name an actor type of this application");
        }

        if (!actors.Store.Enabled)
        {
            return new ActorControlResult(actor, ActorControlOutcome.Refused,
                "Resuming an actor needs the actor registry of a message store, which this application has none of");
        }

        await actors.ParkRecordedAsync(identity, token);

        var record = await actors.Store.FindAsync(identity, token);
        if (record == null) return new ActorControlResult(actor, ActorControlOutcome.NotFound, $"No actor {identity} is registered");

        // GH-7125. An actor that parked on another node a moment ago is written to its row in the background, and only that
        // node knows about it until then. Ask before refusing, so the answer does not depend on which node was asked
        if (record.Status is ActorStatus.Active or ActorStatus.Passivated && await parkingWrittenElsewhereAsync(identity, token))
        {
            record = await actors.Store.FindAsync(identity, token) ?? record;
        }

        if (record.Status != ActorStatus.Paused)
        {
            return new ActorControlResult(actor, ActorControlOutcome.Refused, $"Actor {identity} is not paused");
        }

        await actors.Store.ResumeAsync(identity, actors.Clock.GetUtcNow(), token);
        var unreached = await applyOnOwnerAsync(identity, false, null, token);

        _runtime.Logger.LogInformation("Resumed actor {Actor}", identity);
        return new ActorControlResult(actor, ActorControlOutcome.Accepted, $"Resumed actor {identity}{unreached}");
    }

    // GH-7125. Whether another node was asked to finish writing a parking of the actor. Not when this node owns its slot:
    // ParkRecordedAsync() above has already waited for that. Outside Balanced mode there is no other node to ask
    private async Task<bool> parkingWrittenElsewhereAsync(string identity, CancellationToken token)
    {
        if (!actors.TryResolve(identity, out var type, out _, out var tenant) || actors.SlotFor(type, identity, tenant).IsOwned)
        {
            return false;
        }

        var answers = await actors.AskEveryPeerAsync<ActorParkingAwaited>(new AwaitActorParking(identity),
            $"finish writing the parking of actor {identity}", token);
        return answers.Length > 0;
    }

    // GH-6339 / GH-6405. Outside the mailbox, which a pause holds still, and in effect before the control answers: right
    // here when this node owns the actor's slot, and otherwise on whichever live node owns it, which acknowledges it.
    // A slot that no node owns right now reads the registry row, written first, when it starts. Returns a note for the
    // answer when a node that might own the slot could not be reached
    private async Task<string?> applyOnOwnerAsync(string identity, bool paused, string? reason, CancellationToken token)
    {
        var applied = paused
            ? actors.PauseLocally(identity, reason)
            : await actors.ResumeLocallyAsync(identity, token);

        if (applied) return null;

        // Every live node rather than the owner the persisted assignments name, which lag behind a handover: only the
        // node whose slot listener runs right now applies it
        var answers = await actors.AskEveryPeerAsync<ActorPauseApplied>(new ApplyActorPause(identity, paused, reason),
            $"{(paused ? "pause" : "resume")} actor {identity}", token);
        if (answers.Any(x => x.Answer?.OwnsSlot == true)) return null;

        var unreached = ActorRuntime.UnreachedIn(answers);
        return unreached == null
            ? null
            : $". Node(s) {unreached} could not be reached; if one of them owns the actor's slot, it applies this when the slot next starts";
    }

    public Task<ActorControlResult> CancelReminderAsync(Uri actor, string name, CancellationToken token = default) =>
        reminderControlAsync(actor, name, ActorReminderControl.Cancel, null, token);

    public Task<ActorControlResult> RescheduleReminderAsync(Uri actor, string name, DateTimeOffset nextDue,
        CancellationToken token = default) =>
        reminderControlAsync(actor, name, ActorReminderControl.Reschedule, nextDue, token);

    public Task<ActorControlResult> FireReminderNowAsync(Uri actor, string name, CancellationToken token = default) =>
        reminderControlAsync(actor, name, ActorReminderControl.FireNow, null, token);

    // GH-6348. Through the actor's mailbox like stop and passivate. Nothing completes saga state, so a tenant's actor is
    // never refused
    private async Task<ActorControlResult> reminderControlAsync(Uri actor, string name, ActorReminderControl control,
        DateTimeOffset? nextDue, CancellationToken token)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);

        var identity = actor.ToString();
        if (actors.TryResolve(identity, out _, out _, out _) && actors.Store.Enabled)
        {
            var reminders = await actors.Store.RemindersForAsync(identity, token);
            var found = reminders.Any(x => x.Name == name && !ActorReplyTokens.IsAnsweredMarker(x));
            if (!found && await actors.Store.FindAsync(identity, token) != null)
            {
                return new ActorControlResult(actor, ActorControlOutcome.NotFound,
                    $"Actor {identity} has no reminder named '{name}'");
            }
        }

        var verb = control switch
        {
            ActorReminderControl.Cancel => $"cancel its reminder '{name}'",
            ActorReminderControl.Reschedule => $"move its reminder '{name}' to {nextDue:O}",
            _ => $"fire its reminder '{name}' now"
        };

        return await controlAsync(actor, a => new ControlActorReminder(a, name, control, nextDue), verb, false, token);
    }

    public async Task<ActorControlResult> CancelStepAsync(Uri actor, CancellationToken token = default)
    {
        var identity = actor.ToString();
        if (!actors.TryResolve(identity, out var type, out _, out var tenant))
        {
            return new ActorControlResult(actor, ActorControlOutcome.UnknownActorType,
                $"{identity} does not name an actor type of this application");
        }

        if (actors.CancelStepLocally(identity))
        {
            return new ActorControlResult(actor, ActorControlOutcome.Accepted,
                $"Cancelled the running step of actor {identity}");
        }

        // GH-6412. Not running here. The node that runs it cancels it, and this answers once it has
        var answers = await actors.AskEveryPeerAsync<ActorStepCancelApplied>(new ApplyActorStepCancel(identity),
            $"cancel the running step of actor {identity}", token);

        var running = answers.FirstOrDefault(x => x.Answer?.Cancelled == true);
        if (running.Answer != null)
        {
            return new ActorControlResult(actor, ActorControlOutcome.Accepted,
                $"Cancelled the running step of actor {identity} on node {running.Node.AssignedNodeNumber}");
        }

        var unreached = ActorRuntime.UnreachedIn(answers);
        return new ActorControlResult(actor, ActorControlOutcome.Refused, unreached == null
            ? $"Actor {identity} is not running a step on any node"
            : $"Actor {identity} is not running a step on any node that answered. Node(s) {unreached} could not be reached");
    }

    public ActorProgress? ProgressOf(Uri actor) => actors.LocalProgressOf(actor.ToString());

    public async Task<IReadOnlyList<ActorMailboxDepth>> DeepestMailboxesAsync(int count = 10,
        CancellationToken token = default)
    {
        if (count <= 0) throw new ArgumentOutOfRangeException(nameof(count));

        var depths = new List<ActorMailboxDepth>(actors.DeepestMailboxesLocally(count));
        var answers = await actors.AskEveryPeerAsync<DeepestActorMailboxes>(new QueryDeepestActorMailboxes(count),
            "report its deepest actor mailboxes", token);
        foreach (var answer in answers)
        {
            if (answer.Answer != null) depths.AddRange(answer.Answer.Depths);
        }

        return depths.OrderByDescending(x => x.Depth).ThenBy(x => x.Actor, StringComparer.Ordinal).Take(count).ToArray();
    }

    public async Task<ActorProgress?> ProgressAsync(Uri actor, CancellationToken token = default)
    {
        var identity = actor.ToString();
        if (!actors.TryResolve(identity, out var type, out _, out var tenant)) return null;

        var slot = actors.SlotFor(type, identity, tenant);
        if (slot.IsOwned) return actors.LocalProgressOf(identity);

        var owner = await ownerOfAsync(slot, token);
        if (owner?.ControlUri == null || owner.NodeId == _runtime.Options.UniqueNodeId) return null;

        try
        {
            var report = await _runtime.Agents.InvokeAsync<ActorProgressReport>(
                new NodeDestination(owner.NodeId, owner.ControlUri), new QueryActorProgress(identity), 10.Seconds());

            return report?.Progress;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            _runtime.Logger.LogWarning(e, "Could not ask node {Node} for the progress of actor {Actor}",
                owner.AssignedNodeNumber, identity);
            return null;
        }
    }
}

/// <summary>
///     GH-6256. Runs the controls of <see cref="IActorRegistry" /> inside the actor's own mailbox. Registered by
///     <c>opts.UseActors()</c>; not meant to be called directly.
/// </summary>
public static class ActorControlHandler
{
    public static async Task Handle(StopActor command, MessageContext context, CancellationToken cancellation)
    {
        if (context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors }) return;
        if (!actors.TryResolve(command.ActorUri, out var type, out var id, out var tenant)) return;

        (context.Envelope?.ActorActivation as ActorActivation)?.Evict();

        // GH-6336. A tenant's actor is completed in its tenant's saga storage
        var result = await context.Runtime.SagaStorage.CompleteSagaAsync(type.Type.FullNameInCode(), id,
            $"Stopped with {nameof(IActorRegistry)}.{nameof(IActorRegistry.StopAsync)}()", tenant, cancellation);

        await actors.CompleteAsync(command.ActorUri, cancellation);

        context.Runtime.Logger.LogInformation("Stopped actor {Actor}: {Outcome}", command.ActorUri, result.Outcome);
    }

    public static void Handle(CancelActorStep command, MessageContext context)
    {
        if (context.Runtime is WolverineRuntime { Actors: ActorRuntime actors })
        {
            actors.CancelStepLocally(command.ActorUri);
        }
    }

    /// <summary>
    ///     GH-6348. Change one reminder in the actor's own mailbox, in the reminder table and in the slot's memory alike, so
    ///     the node that delivers reminders sees the change at once
    /// </summary>
    public static async Task Handle(ControlActorReminder command, MessageContext context, CancellationToken cancellation)
    {
        if (context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors }) return;
        if (!actors.TryResolve(command.ActorUri, out var type, out _, out var tenant)) return;

        var slot = actors.SlotFor(type, command.ActorUri, tenant);
        var current = slot.Reminders.Find(command.ActorUri, command.Name);
        if (current == null && actors.Store.Enabled)
        {
            current = (await actors.Store.RemindersForAsync(command.ActorUri, cancellation))
                .FirstOrDefault(x => x.Name == command.Name);
        }

        if (current == null)
        {
            context.Runtime.Logger.LogInformation("Actor {Actor} has no reminder {Reminder} to {Control}",
                command.ActorUri, command.Name, command.Control);
            return;
        }

        // GH-6410. "Now" is the application's clock, which the slot judges the reminder by
        var now = actors.Clock.GetUtcNow();
        var change = command.Control switch
        {
            ActorReminderControl.Cancel => ActorReminderChange.Delete(command.ActorUri, command.Name),
            ActorReminderControl.Reschedule => ActorReminderChange.Replace(current with
            {
                NextDue = command.NextDue ?? now
            }),
            _ => ActorReminderChange.Replace(current with { NextDue = now })
        };

        if (actors.Store.Enabled)
        {
            await actors.Store.ApplyReminderChangesAsync([change], cancellation);
        }

        slot.Reminders.Apply([change]);

        context.Runtime.Logger.LogInformation("Applied {Control} to reminder {Reminder} of actor {Actor}",
            command.Control, command.Name, command.ActorUri);
    }

    public static void Handle(PauseActor command, MessageContext context)
    {
        if (context.Runtime is WolverineRuntime { Actors: ActorRuntime actors })
        {
            actors.PauseLocally(command.ActorUri, command.Reason);
        }
    }

    public static async Task Handle(ResumeActor command, MessageContext context, CancellationToken cancellation)
    {
        if (context.Runtime is WolverineRuntime { Actors: ActorRuntime actors })
        {
            await actors.ResumeLocallyAsync(command.ActorUri, cancellation);
        }
    }

    public static void Handle(PurgeActorTenant command, MessageContext context)
    {
        if (context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors }) return;

        var evicted = actors.EvictTenantLocally(command.TenantId);
        context.Runtime.Logger.LogInformation("Dropped {Count} actor(s) of purged tenant {TenantId} from this node",
            evicted, command.TenantId);
    }

    public static async Task Handle(PassivateActor command, MessageContext context, CancellationToken cancellation)
    {
        if (context.Runtime is not WolverineRuntime { Actors: ActorRuntime actors }) return;

        var activation = context.Envelope?.ActorActivation as ActorActivation;
        if (activation != null)
        {
            // GH-6957. This is the actor's own turn: its OnPassivating method runs on the copy in memory before the copy
            // is forgotten
            await actors.RunOnPassivatingAsync(activation.ActorUri, activation.PeekInstance(), cancellation);
            activation.Evict();

            // Its next message marks it Active again
            activation.IsRegistered = false;

            // GH-6343
            actors.Metrics.Passivated(activation.Alias, ActorMetrics.Requested);
        }

        if (actors.Store.Enabled)
        {
            await actors.Store.SetStatusAsync(command.ActorUri, ActorStatus.Passivated, actors.Clock.GetUtcNow(),
                cancellation);
        }
    }
}
