using System.Collections.Concurrent;
using Microsoft.Extensions.Hosting;
using ImTools;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration.Capabilities;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. The actor types of an application and the slots they are placed on. Built once at startup, after the
///     handler graph, and only when actors are turned on with <c>opts.UseActors(...)</c>.
/// </summary>
internal sealed class ActorRuntime : IActorsRuntime
{
    private readonly ActorType[] _types;
    private ImHashMap<Type, ActorType> _byType = ImHashMap<Type, ActorType>.Empty;
    private ImHashMap<Type, ActorType[]> _byMessageType = ImHashMap<Type, ActorType[]>.Empty;
    private readonly Dictionary<string, ActorType> _byAlias = new();

    private ActorRuntime(WolverineRuntime runtime, ActorOptions options, ActorType[] types)
    {
        Runtime = runtime;
        Options = options;
        _types = types;

        foreach (var type in types)
        {
            _byType = _byType.AddOrUpdate(type.Type, type);
            _byAlias[type.Alias] = type;

            foreach (var messageType in type.MessageTypes)
            {
                var existing = _byMessageType.TryFind(messageType, out var found) ? found : [];
                _byMessageType = _byMessageType.AddOrUpdate(messageType, [..existing, type]);
            }
        }

        // GH-6343
        Metrics = new ActorMetrics(this, runtime.Meter, runtime.Options.ServiceName);

        // GH-7094
        ProgressDeliveries = new ActorProgressDeliveries(runtime.Logger, ActorProgressDeliveries.AfterTheStep);

        // GH-6410. Reminders come due on the application's clock, as scheduled messages do (GH-6174)
        Clock = runtime.DurabilitySettings.Clock;
        foreach (var slot in AllSlots())
        {
            slot.Metrics = Metrics;
            slot.Clock = Clock;
            slot.Actors = this;
        }
    }

    /// <summary>
    ///     GH-6410. The application's clock (<see cref="DurabilitySettings.Clock" />): the registered
    ///     <see cref="TimeProvider" />, or the system clock. Every reminder due time is computed and judged on it, and
    ///     (GH-6821) so is housekeeping: idle passivation, the completed-actor purge, registry timestamps and the
    ///     stale-node cutoff
    /// </summary>
    public TimeProvider Clock { get; }

    /// <summary>
    ///     GH-6343. The actor runtime's instruments
    /// </summary>
    public ActorMetrics Metrics { get; }

    /// <summary>
    ///     GH-7094. The ended long-running steps whose observers have yet to hear all of their reports
    /// </summary>
    internal ActorProgressDeliveries ProgressDeliveries { get; }

    public Task DrainProgressReportsAsync()
    {
        var drain = Runtime.Options.Durability.DrainTimeout;
        return ProgressDeliveries.DrainAsync(drain < ActorProgressDeliveries.WhenStopping
            ? drain
            : ActorProgressDeliveries.WhenStopping);
    }

    public WolverineRuntime Runtime { get; }
    public ActorOptions Options { get; }

    public IReadOnlyList<ActorType> Types => _types;

    public IEnumerable<ActorTopology> Topologies => Options.AllTopologies();

    public ActorType? TypeFor(Type actorType) => _byType.TryFind(actorType, out var type) ? type : null;

    public ActorType? TypeForAlias(string alias) => _byAlias.TryGetValue(alias, out var type) ? type : null;

    public bool HandlesMessage(Type messageType) => TypesHandling(messageType).Length != 0;

    /// <summary>
    ///     GH-6943. The actor is already parked in memory: record it on its registry row (Paused, the reason, and the
    ///     parked flag), count it and log it, without holding up the mailbox
    /// </summary>
    /// <summary>GH-6942. The deepest mailboxes of the actors in the slots this node owns, deepest first</summary>
    internal IReadOnlyList<ActorMailboxDepth> DeepestMailboxesLocally(int count)
    {
        var node = Runtime.Options.Durability.AssignedNodeNumber;
        return AllSlots().Where(x => x.IsOwned)
            .SelectMany(slot => slot.Activations.Select(a => new ActorMailboxDepth(a.ActorUri, a.QueueCount, slot.Index, node)))
            .Where(x => x.Depth > 0)
            .OrderByDescending(x => x.Depth)
            .Take(count)
            .ToArray();
    }

    internal void ParkInBackground(ActorActivation activation, string cause, Exception? lastFailure)
    {
        var reason = activation.PausedReason ?? "Parked";
        Metrics.Parked(activation.Alias, cause);
        Runtime.Logger.LogWarning(lastFailure,
            "Actor {Actor} is parked and holds its messages until it is resumed with IActorRegistry.ResumeAsync(): {Reason}",
            activation.ActorUri, reason);

        if (!Store.Enabled) return;

        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _parksBeingRecorded[activation.ActorUri] = recorded.Task;

        _ = Task.Run(async () =>
        {
            try
            {
                await recordParkingAsync(activation, reason, Runtime.Cancellation).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (Runtime.Cancellation.IsCancellationRequested)
            {
                // The host is stopping
            }
            finally
            {
                _parksBeingRecorded.TryRemove(new KeyValuePair<string, Task>(activation.ActorUri, recorded.Task));
                recorded.SetResult();
            }
        });
    }

    private static readonly TimeSpan[] ParkingRetryPauses =
        [250.Milliseconds(), 1.Seconds(), 5.Seconds(), 15.Seconds(), 30.Seconds()];

    // Only the registry row lets a parked actor be resumed, so a write that fails is tried again for as long as the actor
    // is parked here. Once its slot moved on, the next owner decides for itself
    private async Task recordParkingAsync(ActorActivation activation, string reason, CancellationToken token)
    {
        for (var attempt = 0; isParkedHere(activation); attempt++)
        {
            try
            {
                if (await Store.ParkAsync(activation.ActorUri, reason, Clock.GetUtcNow(), token).ConfigureAwait(false)) return;

                // An actor is registered by its first successful message, and this one may never have had one
                if (activation.PurgedWhileRunning ||
                    !TryResolve(activation.ActorUri, out var type, out var id, out var tenantId)) return;

                await Store.RegisterAsync(type.RecordFor(activation.ActorUri, id, tenantId, Clock.GetUtcNow()), token)
                    .ConfigureAwait(false);
                await Store.ParkAsync(activation.ActorUri, reason, Clock.GetUtcNow(), token).ConfigureAwait(false);

                if (activation.PurgedWhileRunning) await ForgetRegistrationAsync(activation, token).ConfigureAwait(false);
                return;
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                var pause = ParkingRetryPauses[Math.Min(attempt, ParkingRetryPauses.Length - 1)];
                Runtime.Logger.LogError(e,
                    "Could not record that actor {Actor} is parked, so it cannot be resumed yet. Trying again in {Pause}",
                    activation.ActorUri, pause);

                // Real time, not the application's clock: this waits for the database
                await Task.Delay(pause, token).ConfigureAwait(false);
            }
        }
    }

    private bool isParkedHere(ActorActivation activation)
    {
        return activation.IsParked && TryResolve(activation.ActorUri, out var type, out _, out var tenantId) &&
               SlotFor(type, activation.ActorUri, tenantId) is { IsOwned: true } slot &&
               slot.TryFind(activation.ActorUri, out var current) && ReferenceEquals(current, activation);
    }

    // Actor uri -> the write of its parking to the registry row, while that runs. Only a parking and a resume touch it
    private readonly ConcurrentDictionary<string, Task> _parksBeingRecorded = new();

    /// <summary>
    ///     An actor parks in memory at once and on its registry row a moment later. Wait for the row when this node is
    ///     writing it right now, so a resume does not read a row that still says the actor runs
    /// </summary>
    internal Task ParkRecordedAsync(string actorUri, CancellationToken token) =>
        _parksBeingRecorded.TryGetValue(actorUri, out var recorded) ? recorded.WaitAsync(token) : Task.CompletedTask;

    public DeliveryOptions? AddressReply(Envelope incoming, Type messageType, DeliveryOptions? options)
    {
        if (!incoming.Headers.TryGetValue(EnvelopeConstants.ActorRequestIdKey, out var requestId) || requestId.IsEmpty())
        {
            return options;
        }

        // A message that already says which request it belongs to, such as a request of the handler's own, is left alone
        if (options != null && options.Headers.ContainsKey(EnvelopeConstants.ActorRequestIdKey)) return options;

        // Only the request carries the asking actor as its call chain; a reply carries none
        var origin = ActorCallChain.OriginOf(incoming);
        if (origin == null || !TryResolve(origin, out var type, out var id, out var tenantId)) return options;
        if (Array.IndexOf(TypesHandling(messageType), type) < 0) return options;

        options ??= new DeliveryOptions();
        options.SagaId ??= id;
        if (tenantId != null) options.TenantId ??= tenantId;
        options.Headers[EnvelopeConstants.ActorRequestIdKey] = requestId;
        return options;
    }

    public ActorType[] TypesHandling(Type messageType) =>
        _byMessageType.TryFind(messageType, out var types) ? types : [];

    public IEnumerable<ActorSlot> AllSlots() => Topologies.SelectMany(x => x.Slots);

    /// <summary>
    ///     Find the actor types among the handlers, and refuse anything that cannot run as an actor. Null when the
    ///     application does not use actors.
    /// </summary>
    public static ActorRuntime Build(WolverineRuntime runtime, IServiceContainer container, ActorOptions actorOptions)
    {
        var options = runtime.Options;
        var actorChains = options.HandlerGraph.Chains.OfType<SagaChain>()
            .Where(x => ActorTypes.IsActorType(x.SagaType))
            .ToArray();

        if (options.Durability.Mode is DurabilityMode.MediatorOnly or DurabilityMode.Serverless
            or DurabilityMode.ServerlessWithOutbox && !options.LightweightMode)
        {
            throw new InvalidActorException(
                $"Actors are placed on global partitioned slots owned by exclusive listener agents, and Durability.Mode {options.Durability.Mode} runs none. Run this host in Solo or Balanced mode, or remove opts.{nameof(WolverineActorsExtensions.UseActors)}()");
        }

        var defaultTopology = actorOptions.Topology;

        var reminderBodies = ActorReminderBodies.For(actorOptions);

        var types = new Dictionary<Type, ActorType>();
        foreach (var chain in actorChains)
        {
            if (!types.TryGetValue(chain.SagaType, out var type))
            {
                // GH-6259. An actor type may have slots of its own
                var typeOptions = actorOptions.OptionsFor(chain.SagaType);
                var topology = typeOptions.Topology ?? defaultTopology ?? throw new InvalidActorException(
                    $"Actor type {chain.SagaType.FullNameInCode()} has no global partitioned topology: give opts.{nameof(WolverineActorsExtensions.UseActors)}() one, such as actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues(\"actors\", 8)), or the actor type its own with actors.ForActor<T>(x => x.GlobalPartitioned(...))");

                type = new ActorType(chain.SagaType, topology)
                {
                    ReminderBodies = reminderBodies,
                    IdleTimeout = typeOptions.IdleTimeout,
                    ExpectProgressWithin = typeOptions.ExpectProgressWithin ?? actorOptions.ExpectProgressWithin,

                    // GH-5632. Explicit, or as long as the actor type keeps its completed saga state, which includes
                    // the retention a status endpoint implies (GH-6483)
                    KeepCompletedFor = typeOptions.KeepCompletedFor ?? SagaRetention.For(chain.SagaType, options),

                    // GH-6942 / GH-6943
                    MailboxLimit = typeOptions.MailboxLimitValue,
                    MailboxOverflow = typeOptions.Overflow,
                    FailureBudget = typeOptions.FailureBudget
                };

                // GH-6943. Parking is a pause, so a type that cannot be paused cannot be parked
                if (!type.Pausable && (type.FailureBudget != null ||
                                       type.MailboxLimit != null && type.MailboxOverflow == ActorMailboxOverflow.Park))
                {
                    throw new InvalidActorException(
                        $"Actor type {chain.SagaType.FullNameInCode()} is declared with [Actor(Pausable = false)], so it cannot be parked: remove its failure budget (ParkAfter()) or its mailbox limit's Park policy");
                }
                types[chain.SagaType] = type;

                type.Persistence = assertStorageCanHoldActors(options, container, chain);
                assertNoIdNotProvided(chain.SagaType);

                // GH-6957. Its OnActivated and OnPassivating methods, refused here when Wolverine cannot use them
                type.Lifecycle = (options.Actors as ActorsFeature)?.Lifecycles.For(chain.SagaType);
            }

            // One chain per message type: the actor's slot runs every handler of a message it receives
            var others = options.HandlerGraph.ChainsFor(chain.MessageType).Where(x => !ReferenceEquals(x, chain)).ToArray();
            if (others.Length != 0)
            {
                throw new InvalidActorException(
                    $"Message type {chain.MessageType.FullNameInCode()} is handled by actor type {chain.SagaType.FullNameInCode()} and by {others.Select(x => x.Description).Join(", ")}. A message for an actor runs in the actor's mailbox on the node that owns the actor, so it cannot also be handled anywhere else. Use a separate message type.");
            }

            type.RegisterMessage(chain.MessageType, chain.SagaIdMember);

            // The actor's topology routes exactly the message types its actors handle
            type.Topology.Global.Message(chain.MessageType);

            // GH-6255 / C2. A stale copy fails the version check. The copy is evicted with the failure, so one immediate
            // retry loads the actor from storage and normally succeeds; anything after that is the application's own
            // error handling (GH-7023)
            chain.Failures.Add(ConflictRetry.Build());

            // GH-6939. A failed ask is answered with its failure, ahead of every other rule: the caller handles it
            chain.Failures.InsertFirst(ActorAskExtensions.FailureRule());

            // Ahead of that one too: a delivery of a reminder that another node has already fired is dropped
            chain.Failures.InsertFirst(StaleReminders.Rule());
        }

        // GH-6947. Once every actor type is known, since an actor type may be placed with another
        ActorType.UsePlacements(types, type => actorOptions.OptionsFor(type).Placement);

        foreach (var type in types.Values)
        {
            type.AssertDeclaredRemindersAreValid();
            ActorScheduledReminders.AssertValid(type); // GH-6409
        }

        var duplicates = types.Values.GroupBy(x => x.Alias).Where(x => x.Count() > 1).ToArray();
        if (duplicates.Length != 0)
        {
            var group = duplicates[0];
            throw new InvalidActorException(
                $"Actor types {group.Select(x => x.Type.FullNameInCode()).Join(", ")} share the alias '{group.Key}'. Give each one its own name with [Actor(\"...\")]");
        }

        foreach (var used in types.Values.Select(x => x.Topology).Distinct())
        {
            used.Global.AssertValidity();
        }

        return new ActorRuntime(runtime, actorOptions, types.Values.ToArray());
    }

    [System.Diagnostics.CodeAnalysis.UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Actor types come from handler discovery, which roots them.")]
    private static void assertNoIdNotProvided(Type actorType)
    {
        if (actorType.GetMethods().Any(x => x.Name is SagaChain.IdNotProvided or SagaChain.IdNotProvided + "Async"))
        {
            throw new InvalidActorException(
                $"Actor type {actorType.FullNameInCode()} declares {SagaChain.IdNotProvided}(), but a message for an actor must say which actor it is for: it is routed to that actor's slot by its id");
        }
    }

    private static IActorPersistenceSupport assertStorageCanHoldActors(WolverineOptions options,
        IServiceContainer container, SagaChain chain)
    {
        var provider = options.CodeGeneration.GetPersistenceProviders(chain, container);
        var support = provider as IActorPersistenceSupport;

        // GH-6950. An event-sourced actor whose storage is not an event store would otherwise start, and then fail
        // every one of its messages
        var reason = chain.IsEventSourced && provider is not Wolverine.Persistence.EventSourcing.IEventSourcingFrameProvider
            ? $"it is event sourced, and its storage ({provider.GetType().FullNameInCode()}) is not an event store. Store event-sourced actors in Marten, Polecat or Fisher, integrated with IntegrateWithWolverine()"
            : support != null
                ? support.WhyActorIsNotSupported(chain.SagaType, container)
                : $"its saga storage ({provider.GetType().FullNameInCode()}) has no optimistic concurrency check that Wolverine can rely on to fence a stale copy of an actor";

        if (reason != null)
        {
            throw new InvalidActorException($"Actor type {chain.SagaType.FullNameInCode()} cannot be used: {reason}");
        }

        return support!;
    }

    /// <summary>
    ///     GH-6299. How an actor type is configured, for the service capabilities, or null when the type is not one of
    ///     this application's actor types
    /// </summary>
    public ActorDescriptor? Describe(Type actorType)
    {
        var type = TypeFor(actorType);
        if (type == null) return null;

        var topology = type.Topology;
        var descriptor = new ActorDescriptor
        {
            Alias = type.Alias,
            TenantPlacement = type.TenantPlacement,
            Placement = type.PlacementDescription,
            IsEventSourced = actorType.CanBeCastTo<EventSourcedActor>(),
            Pausable = type.Pausable,
            IdleTimeout = type.IdleTimeout,
            KeepCompletedFor = type.KeepCompletedFor,
            ExpectProgressWithin = type.ExpectProgressWithin,
            MailboxLimit = type.MailboxLimit,
            MailboxOverflow = type.MailboxLimit == null ? null : type.MailboxOverflow.ToString(),
            ParkAfterFailures = type.FailureBudget?.Failures,
            ParkWithin = type.FailureBudget?.Within,
            Topology = new ActorTopologyDescriptor
            {
                Name = topology.Name,
                SlotCount = topology.Slots.Length,
                HasOwnSlots = !ReferenceEquals(topology, Options.Topology),
                MaxConcurrentActorsPerSlot = topology.MaxConcurrentActorsPerSlot,
                SlotEndpoints = topology.Slots.Select(x => x.External.Uri.ToString()).ToList(),
                SlotAgents = topology.Slots
                    .Select(x => Wolverine.Runtime.Agents.ExclusiveListenerAgent.AgentUriFor(x.External).ToString()).ToList()
            }
        };

        foreach (var attribute in type.DeclaredReminderAttributes.OrderBy(x => x.Name))
        {
            descriptor.Reminders.Add(new ActorReminderDescriptor
            {
                Name = attribute.Name,
                MessageType = TypeDescriptor.For(attribute.MessageType),
                Interval = attribute.IntervalSeconds > 0 ? TimeSpan.FromSeconds(attribute.IntervalSeconds) : null,
                Cron = attribute.IntervalSeconds > 0 ? null : attribute.Cron,
                Policy = attribute.Policy()?.ToString()
            });
        }

        // The message types whose handler on this actor type takes an ActorStep
        descriptor.StepMessages.AddRange(Runtime.Options.HandlerGraph.SagaChains()
            .Where(x => x.SagaType == actorType)
            .Where(x => x.SagaHandlerCalls().Any(call =>
                call.Method.GetParameters().Any(p => p.ParameterType == typeof(ActorStep))))
            .Select(x => x.MessageType)
            .Distinct()
            .OrderBy(x => x.FullNameInCode())
            .Select(TypeDescriptor.For));

        foreach (var message in Options.Declared)
        {
            if (!TypesHandling(message.GetType()).Contains(type)) continue;

            var id = type.IdFor(message, null);
            descriptor.Declared.Add(new DeclaredActorDescriptor
            {
                MessageType = TypeDescriptor.For(message.GetType()),
                Identity = id == null ? null : type.IdentityFor(id, null)
            });
        }

        return descriptor;
    }

    /// <summary>
    ///     GH-6256. The actor registry of the main message store
    /// </summary>
    public IActorStore Store => Runtime.Storage.Actors;

    /// <summary>
    ///     The actor type and id an identity names, or false for one that is not an actor of this application
    /// </summary>
    public bool TryResolve(string identity, out ActorType type, out string id, out string? tenantId)
    {
        type = null!;
        id = null!;
        tenantId = null;

        if (!Uri.TryCreate(identity, UriKind.Absolute, out var uri)) return false;
        if (!ActorIdentity.TryParse(uri, out var alias, out tenantId, out var parsed)) return false;

        var found = TypeForAlias(alias);
        if (found == null) return false;

        type = found;
        id = parsed;
        return true;
    }

    /// <summary>
    ///     The slot an actor is placed in
    /// </summary>
    public ActorSlot SlotFor(ActorType type, string identity, string? tenantId)
    {
        return type.Topology.SlotFor(type.PlacementKeyFor(identity, tenantId));
    }

    /// <summary>
    ///     GH-6339. Hold one actor still on this node, when this node owns its slot. A slot this node does not own reads
    ///     the pause from the registry row when it starts here. GH-6405: true when this node owns the slot, so the pause
    ///     is in effect here
    /// </summary>
    public bool PauseLocally(string identity, string? reason)
    {
        if (!TryResolve(identity, out var type, out _, out var tenant)) return false;

        var slot = SlotFor(type, identity, tenant);
        if (!slot.IsOwned) return false;

        slot.Pause(identity, reason);
        return true;
    }

    /// <summary>
    ///     GH-6339. Let one actor's mailbox go again on this node, and run what it held. GH-6405: true when this node owns
    ///     the slot, so the actor runs here again
    /// </summary>
    public async ValueTask<bool> ResumeLocallyAsync(string identity, CancellationToken token)
    {
        if (!TryResolve(identity, out var type, out _, out var tenant)) return false;

        var slot = SlotFor(type, identity, tenant);

        // GH-6405. A slot that just started here may still be marking its paused actors from rows it read before the
        // actor was resumed; resuming first would let that mark the actor paused again afterwards
        if (slot.IsOwned) await slot.PausesLoaded.WaitAsync(token).ConfigureAwait(false);

        if (slot.TryFind(identity, out var activation))
        {
            // An owned slot always has its mailbox block
            if (activation.Resume()) slot.Mailbox?.RunResumed(activation);
        }

        return slot.IsOwned;
    }

    /// <summary>
    ///     GH-6259 / GH-6412. Cancel an actor's running long-running step, when it runs on this node. True when it did
    /// </summary>
    public bool CancelStepLocally(string identity)
    {
        if (!TryResolve(identity, out var type, out _, out var tenant)) return false;

        return SlotFor(type, identity, tenant).TryFind(identity, out var activation) && activation.CancelStep();
    }

    /// <summary>
    ///     GH-6259 / GH-6337. The latest progress of an actor's long-running step on this node, or null
    /// </summary>
    public ActorProgress? LocalProgressOf(string identity)
    {
        if (!TryResolve(identity, out var type, out _, out var tenant)) return null;
        return SlotFor(type, identity, tenant).TryFind(identity, out var activation) ? activation.Progress : null;
    }

    /// <inheritdoc />
    public DateTimeOffset? NextReminderDue()
    {
        DateTimeOffset? next = null;
        foreach (var slot in AllSlots().Where(x => x.IsOwned))
        {
            // GH-6339. A paused actor's reminder waits for the actor to be resumed
            var due = slot.Reminders.NextDue(uri => slot.TryFind(uri, out var activation) && activation.IsPaused);
            if (due.HasValue && (next == null || due < next)) next = due;
        }

        return next;
    }

    /// <inheritdoc />
    public int FireDueReminders()
    {
        var now = Clock.GetUtcNow();
        return AllSlots().Select(x => x.Ownership).OfType<ActorSlotOwnership>().Sum(x => x.FireDueReminders(now));
    }

    /// <inheritdoc />
    public bool HasRemindersInFlight() => AllSlots().Any(x => x.Reminders.AnyInFlight);

    /// <inheritdoc />
    public async Task StorageWasClearedAsync(CancellationToken token)
    {
        foreach (var slot in AllSlots().Where(x => x.IsOwned))
        {
            // A slot acquired a moment ago may still be reading the rows that are gone now, and would put them in
            // memory after this dropped everything
            try
            {
                await slot.Loaded.WaitAsync(5.Seconds(), token).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                Runtime.Logger.LogWarning(
                    "Actor slot {Slot} was still loading its actors when the message storage was cleared, and may keep some of them in memory",
                    slot.External.Uri);
            }

            // GH-7138. Their rows are gone, and a drain would wait for them for its whole timeout
            slot.Mailbox?.AbandonHeld();
            slot.DropAll();
        }
    }

    /// <summary>
    ///     Read one actor's reminders from the message store again and make them the ones its slot holds, because another
    ///     writer may have changed them since the slot read them. False when they could not be read: the reminders the slot
    ///     holds stay as they are, and the next message or reminder of the actor tries again. Never throws
    /// </summary>
    internal async Task<bool> RefreshRemindersAsync(ActorSlot slot, string actorUri,
        Func<bool> stillApplies, CancellationToken token)
    {
        if (!Store.Enabled) return true;

        // A starting message with no actor id of its own can run in a slot that is not its actor's
        if (!TryResolve(actorUri, out var type, out _, out var tenant) ||
            !ReferenceEquals(SlotFor(type, actorUri, tenant), slot)) return true;

        try
        {
            var stored = await Store.RemindersForAsync(actorUri, token).ConfigureAwait(false);
            slot.Reminders.Refresh(actorUri, stored, stillApplies, Store.ReminderDueTolerance);
            return true;
        }
        catch (Exception e)
        {
            if (!token.IsCancellationRequested)
            {
                Runtime.Logger.LogWarning(e,
                    "Could not read the reminders of actor {Actor} again after another node may have changed them", actorUri);
            }

            return false;
        }
    }

    // GH-6284. The default status of an actor's HTTP status endpoint
    public Task<ActorProgress?> ProgressOfAsync(Saga actor, string? tenantId, CancellationToken token)
    {
        var type = TypeFor(actor.GetType());
        var id = type?.IdOf(actor);
        if (type == null || id == null) return Task.FromResult<ActorProgress?>(null);

        var registry = (IActorRegistry)Runtime.Services.GetService(typeof(IActorRegistry))!;
        return registry.ProgressAsync(new Uri(type.IdentityFor(id, tenantId)), token);
    }

    /// <summary>
    ///     GH-6256. Record an actor in the registry after its first successful commit on this node. Never throws: the
    ///     message already succeeded, and a failed write is tried again by the actor's next message
    /// </summary>
    internal async ValueTask RegisterAsync(ActorActivation activation, ActorType type, string id, string? tenantId,
        CancellationToken token)
    {
        if (activation.IsRegistered) return;

        if (await RegisterAsync(activation.ActorUri, type, id, tenantId, token).ConfigureAwait(false))
        {
            activation.IsRegistered = true;
        }
    }

    /// <summary>
    ///     GH-6416. Take back the registration a message wrote after its actor's tenant was purged. Never throws
    /// </summary>
    internal async ValueTask ForgetRegistrationAsync(ActorActivation activation, CancellationToken token)
    {
        activation.IsRegistered = false;
        if (!Store.Enabled) return;

        try
        {
            await Store.DeleteAsync(activation.ActorUri, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Runtime.Logger.LogWarning(e, "Could not take back the registration of actor {Actor}, whose tenant was purged",
                activation.ActorUri);
        }
    }

    internal async ValueTask<bool> RegisterAsync(string identity, ActorType type, string id, string? tenantId,
        CancellationToken token)
    {
        if (!Store.Enabled) return false;

        try
        {
            var record = type.RecordFor(identity, id, tenantId, Clock.GetUtcNow());
            await Store.RegisterAsync(record, token).ConfigureAwait(false);
            return true;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Runtime.Logger.LogWarning(e, "Could not record actor {Actor} in the actor registry; its next message tries again",
                identity);
            return false;
        }
    }

    /// <summary>
    ///     GH-6256. An actor completed: drop it from the registry, or keep a declared actor's row as Completed. Never
    ///     throws, for the same reason as registering does
    /// </summary>
    internal async ValueTask CompleteAsync(string identity, CancellationToken token)
    {
        if (!Store.Enabled)
        {
            if (ActorIdentity.AliasOf(identity) is { } completed) Metrics.Completed(completed);
            return;
        }

        try
        {
            // GH-5632. A completed row is kept for as long as its actor type says, then purged by its slot
            var now = Clock.GetUtcNow();
            DateTimeOffset? keepUntil = TryResolve(identity, out var type, out _, out _) && type.KeepCompletedFor is { } keep
                ? now.Add(keep)
                : null;

            await Store.CompleteAsync(identity, now, keepUntil, token).ConfigureAwait(false);

            if (ActorIdentity.AliasOf(identity) is { } alias) Metrics.Completed(alias);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Runtime.Logger.LogWarning(e, "Could not mark completed actor {Actor} in the actor registry", identity);
        }
    }

    /// <summary>
    ///     GH-6256. Start the declared, well-known actors whose registry row is absent. Several nodes starting at once
    ///     is safe: only the node that inserts the row sends the start message
    /// </summary>
    /// <summary>
    ///     GH-6946. The layout of one topology as this node is configured: its slot count, the hashing, and how each
    ///     actor type placed on it is placed, in the order of their aliases
    /// </summary>
    internal ActorLayout LayoutOf(ActorTopology topology) => new()
    {
        Topology = topology.Name,
        SlotCount = topology.Slots.Length,
        Hashing = ActorLayout.CurrentHashing,
        Placement = ActorLayout.WritePlacement(_types.Where(x => ReferenceEquals(x.Topology, topology))
            .Select(x => new KeyValuePair<string, string>(x.Alias, x.PlacementDescription))),
        Recorded = Clock.GetUtcNow()
    };

    /// <inheritdoc />
    public bool HoldsSlotsWhenOutOfTouch => AllSlots().Any(x => x.IsHeldWhenOutOfTouch(Runtime));

    /// <inheritdoc />
    public async Task RunStartupChecksAsync(CancellationToken token)
    {
        warnAboutReloadingOutsideDevelopment();
        warnAboutUnfencedDatabaseSlots();
        warnAboutAConnectionPoolSmallerThanTheActorsConcurrency();
        await checkLayoutsAsync(token).ConfigureAwait(false);
    }

    /// <summary>
    ///     GH-6957. Whether actors of this alias have an <c>OnPassivating</c> method
    /// </summary>
    internal bool HasOnPassivating(string alias) => TypeForAlias(alias)?.HasOnPassivating ?? false;

    /// <summary>
    ///     GH-6957. Call <c>OnPassivating</c> on a copy of an actor that is leaving memory in an orderly way, if its type
    ///     has one and <c>OnActivated</c> ran for this copy. Best effort: it gets
    ///     <see cref="ActorOptions.OnPassivatingTimeout" />, and a failure or a timeout is logged and changes nothing
    ///     else. The caller holds the actor's turn, so no message of the actor runs beside it
    /// </summary>
    internal async ValueTask RunOnPassivatingAsync(string identity, Saga? instance, CancellationToken token)
    {
        if (instance is not IActorCopy copy || !copy.IsActivated()) return;
        Saga actor = instance;

        // Whatever happens next, this copy is done
        copy.MarkActivated(false);

        if (TypeFor(instance.GetType())?.Lifecycle is not { HasOnPassivating: true } lifecycle) return;

        TryResolve(identity, out _, out _, out var tenantId);

        var timeout = Options.OnPassivatingTimeout;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(token);
        try
        {
            cancellation.CancelAfter(timeout);

            // Off this thread, so a method that blocks cannot hold the passivation past its timeout
            await Task.Run(() => lifecycle.PassivatingAsync(Runtime, actor, tenantId, cancellation.Token),
                CancellationToken.None).WaitAsync(timeout, token).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            Runtime.Logger.LogWarning(
                "{Method} of actor {Actor} did not finish within {Timeout}. The actor leaves memory all the same",
                ActorLifecycleMethods.OnPassivating, identity, timeout);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // The slot moved on, or the application is stopping
        }
        catch (Exception e)
        {
            Runtime.Logger.LogWarning(e, "{Method} of actor {Actor} failed. The actor leaves memory all the same",
                ActorLifecycleMethods.OnPassivating, identity);
        }
    }

    private ActorMessageBudget? _messageBudget;

    /// <summary>
    ///     GH-7061. This node's budget of actor messages running at once, sized from the main message store's connection
    ///     pool unless <see cref="ActorOptions.MaxConcurrentActorMessagesPerNode" /> says otherwise. Built on first use,
    ///     once the message store is known
    /// </summary>
    internal ActorMessageBudget MessageBudget =>
        LazyInitializer.EnsureInitialized(ref _messageBudget,
            () => ActorMessageBudget.For(Options.MaxConcurrentActorMessagesPerNode, connectionPoolSize()))!;

    private int? connectionPoolSize()
    {
        var store = Runtime.Storage is Wolverine.Persistence.Durability.MultiTenantedMessageStore tenanted
            ? tenanted.Main
            : Runtime.Storage;
        return (store as IConnectionPoolSize)?.MaxConnectionPoolSize;
    }

    // GH-7061. Each slot runs up to MaxConcurrentActorsPerSlot actor messages at once, and each holds a database connection
    // for its transaction, so a node that owns every slot may ask for slots x MaxConcurrentActorsPerSlot connections at
    // once. Past the message store's pool, handlers wait for a connection, and those that wait past the pool's timeout
    // fail with the driver's own exception, which no actor rule handles, and are dead-lettered after their retries. The
    // perf rig lost 1,431 of 10,000 new actors that way (4 slots x 50 against Npgsql's default pool of 100). A warning
    // for now; a per-node activation budget comes with the mailbox work (GH-6942)
    private void warnAboutAConnectionPoolSmallerThanTheActorsConcurrency()
    {
        if (connectionPoolSize() is not { } pool) return;

        var topologies = Topologies
            .Select(x => (x.Name, Slots: x.Slots.Length, Limit: x.MaxConcurrentActorsPerSlot))
            .ToArray();
        var total = topologies.Sum(x => x.Slots * x.Limit);

        // The node-wide budget caps what the slots together may run
        var budget = MessageBudget.Limit;
        var atOnce = budget.HasValue ? Math.Min(total, budget.Value) : total;
        if (atOnce <= pool) return;

        var breakdown = string.Join("; ", topologies.Select(x =>
            $"'{x.Name}' with {x.Slots} slots x MaxConcurrentActorsPerSlot {x.Limit} = {x.Slots * x.Limit}"));
        var budgetText = budget.HasValue
            ? $"MaxConcurrentActorMessagesPerNode {budget.Value}"
            : "MaxConcurrentActorMessagesPerNode turned off";

        Runtime.Logger.LogWarning(
            "The actors of this node can run {AtOnce} actor messages at once ({Topologies}; {Budget}), and each holds a database connection for its transaction, but the message store has a connection pool of {Pool}, which Wolverine's own durability work shares. Under a burst, such as many new actors at once or a slot's backlog after a failover, handlers wait for a connection, and those that wait past the pool's timeout fail and are dead-lettered after their retries. Leave MaxConcurrentActorMessagesPerNode unset to size it from the pool, raise the pool (Max Pool Size in the connection string, Maximum Pool Size on MySQL), or lower MaxConcurrentActorsPerSlot",
            atOnce, breakdown, budgetText, pool);
    }

    // GH-6945. The database queue transports whose listeners can hold the fence's lock
    private static readonly string[] _fenceableSchemes = ["postgresql", "sqlserver", "mysql", "oracle"];

    // GH-6945 / GH-7056. Since 7.5 the slots of a Balanced cluster on PostgreSQL, SQL Server, MySQL or Oracle queues are
    // fenced unless the application turned the fence off (Oracle's since the 7.5 follow-up, with the Oracle transport
    // failing a node at startup that lacks EXECUTE on SYS.DBMS_LOCK). A cluster sharing database queue slots without the
    // fence is warned about: a hung owner that wakes up after its slots moved reads them next to the new owner until it
    // hears of the move, and their saves conflict
    private void warnAboutUnfencedDatabaseSlots()
    {
        var durability = Runtime.Options.Durability;
        if (durability.Mode != DurabilityMode.Balanced) return;

        foreach (var topology in Topologies)
        {
            var external = topology.Slots.FirstOrDefault()?.External;
            var scheme = external?.Uri.Scheme;
            if (external == null || scheme == null || !_fenceableSchemes.Contains(scheme)) continue;
            if (durability.FencesListenerOn(external)) continue;

            Runtime.Logger.LogWarning(
                "Actor topology '{Topology}' runs its slots on {Scheme} queues shared by the nodes of a Balanced cluster without the database queue fence, because opts.Durability.FenceExclusiveDatabaseQueueListeners is set to false. A node that hangs and wakes up after its slots moved goes on reading them next to their new owner until it hears of the move: the version check keeps each actor's state right, but both nodes run handlers for the same actor in that window and their saves conflict. After an actor's one retry for a conflict, the application's own error handling for a ConcurrencyException decides, and without a rule such as opts.Policies.OnException<ConcurrencyException>().RetryTimes(3) the message is dead-lettered. Leave FenceExclusiveDatabaseQueueListeners unset, or set it to true, to have the database keep a second reader off a slot (on Oracle queues that needs EXECUTE on SYS.DBMS_LOCK)",
                topology.Name, scheme);
        }
    }

    // GH-6949. A testing switch, which makes every message load its actor
    private void warnAboutReloadingOutsideDevelopment()
    {
        if (!Options.ReloadOnEveryMessage) return;

        var environment = Runtime.Services.GetService(typeof(IHostEnvironment)) as IHostEnvironment;
        if (environment == null || environment.IsDevelopment()) return;

        Runtime.Logger.LogWarning(
            "ActorOptions.ReloadOnEveryMessage is on in the {Environment} environment: every actor message loads its actor from storage, and no actor is kept in memory. It is meant for tests",
            environment.EnvironmentName);
    }

    private async Task checkLayoutsAsync(CancellationToken token)
    {
        if (Runtime.Storage.Actors is not IActorLayoutStore layouts)
        {
            Runtime.Logger.LogDebug("The actor store {Store} keeps no topology layouts, so the layout check is skipped",
                Runtime.Storage.Actors.GetType().Name);
            return;
        }

        foreach (var topology in _types.Select(x => x.Topology).Distinct())
        {
            var mine = LayoutOf(topology);

            ActorLayout? recorded;
            try
            {
                recorded = await layouts.LoadLayoutAsync(topology.Name, token).ConfigureAwait(false);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                // The check must never be why a node cannot start, say when its tables are not built yet
                Runtime.Logger.LogWarning(e, "Could not read the recorded layout of actor topology {Topology}; it is not checked",
                    topology.Name);
                continue;
            }

            if (recorded == null)
            {
                await saveLayoutAsync(layouts, mine, token).ConfigureAwait(false);
                Runtime.Logger.LogInformation("Recorded the layout of actor topology {Layout}", mine);
                continue;
            }

            // An actor type recorded on this topology that this node places on slots of its own moves every actor of it
            var differences = mine.DifferencesFrom(recorded).ToList();
            var elsewhere = _types.Where(x => !ReferenceEquals(x.Topology, topology)).ToDictionary(x => x.Alias, x => x.Topology.Name);
            foreach (var alias in recorded.PlacementByAlias().Keys.Where(elsewhere.ContainsKey).Order(StringComparer.Ordinal))
            {
                differences.Add($"actor type '{alias}' placed on topology '{elsewhere[alias]}' where this topology is recorded");
            }

            if (differences.Count == 0)
            {
                // The node may add an actor type the record does not have yet
                var merged = mine.MergedWith(recorded, elsewhere.Keys);
                if (merged.Placement != recorded.Placement)
                {
                    await saveLayoutAsync(layouts, merged, token).ConfigureAwait(false);
                }

                continue;
            }

            var others = await otherLiveNodesAsync(token).ConfigureAwait(false);
            var described = string.Join(", and ", differences);

            if (others.Count == 0)
            {
                // Nothing else places actors by the old layout, so this one becomes the layout
                await saveLayoutAsync(layouts, mine, token).ConfigureAwait(false);
                Runtime.Logger.LogWarning(
                    "The layout of actor topology '{Topology}' changed: this node has {Differences}. No other node is alive, so the new layout is recorded. Actors and reminders are found by the new layout; messages still waiting in a slot are handled by whichever node owns that slot now",
                    topology.Name, described);
                continue;
            }

            var message =
                $"This node disagrees with the recorded layout of actor topology '{topology.Name}' while {others.Count} other node(s) ({string.Join(", ", others)}) are alive: it has {described}. Nodes that disagree place the same actor in different slots, so two nodes can each hold a copy of it. Give every node the same configuration, or stop every node to change the layout";

            if (Options.RefuseLayoutMismatch)
            {
                throw new InvalidActorException(message + ". Refused because ActorOptions.RefuseLayoutMismatch is on");
            }

            Runtime.Logger.LogError(message);
        }
    }

    private async Task saveLayoutAsync(IActorLayoutStore layouts, ActorLayout layout, CancellationToken token)
    {
        try
        {
            await layouts.SaveLayoutAsync(layout, token).ConfigureAwait(false);
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Runtime.Logger.LogWarning(e, "Could not record the layout of actor topology {Layout}", layout);
        }
    }

    // Nodes whose last health check is recent enough that they may still own slots. A Solo node is the only node
    // there is, and registers no node row for others to see
    private async Task<IReadOnlyList<string>> otherLiveNodesAsync(CancellationToken token)
    {
        if (Runtime.Options.Durability.Mode == DurabilityMode.Solo) return [];

        try
        {
            var nodes = await Runtime.Storage.Nodes.LoadAllNodesAsync(token).ConfigureAwait(false);
            var now = Clock.GetUtcNow();
            var stale = Runtime.Options.Durability.StaleNodeTimeout;
            return nodes
                .Where(x => x.NodeId != Runtime.Options.UniqueNodeId && now - x.LastHealthCheck < stale)
                .Select(x => $"node {x.AssignedNodeNumber} on {x.Description}")
                .ToArray();
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            // Unknown: treat other nodes as alive, so a disagreeing node never quietly rewrites the layout
            Runtime.Logger.LogWarning(e, "Could not read which nodes are alive for the actor layout check");
            return ["nodes that could not be read"];
        }
    }

    public async Task DeclareWellKnownActorsAsync(CancellationToken token)
    {
        foreach (var message in Options.Declared)
        {
            var types = TypesHandling(message.GetType());
            if (types.Length != 1)
            {
                throw new InvalidActorException(
                    $"Declared actor message {message.GetType().FullNameInCode()} must start exactly one actor type, but {types.Length} actor types handle it");
            }

            var type = types[0];
            var id = type.IdFor(message, null) ?? throw new InvalidActorException(
                $"Declared actor message {message.GetType().FullNameInCode()} does not carry the id of the actor it starts");

            var identity = type.IdentityFor(id, null);
            var record = type.RecordFor(identity, id, null, Clock.GetUtcNow()) with { Declared = true };

            if (await Store.DeclareAsync(record, token).ConfigureAwait(false))
            {
                Runtime.Logger.LogInformation("Starting declared actor {Actor}", identity);
                await new MessageBus(Runtime).SendAsync(message).ConfigureAwait(false);
            }
        }
    }

    /// <summary>GH-7047. The ask of the HTTP endpoints and gRPC methods Wolverine generates</summary>
    public Task<T> AskAsync<T>(IMessageBus bus, object message, TimeSpan? timeout, CancellationToken cancellation) =>
        bus.AskActorAsync<T>(message, timeout, cancellation);

    /// <summary>
    ///     GH-6256. Forget every actor of a tenant: its copies and reminders on every live node, then its registry and
    ///     reminder rows. Run by <see cref="IActorRegistry.PurgeTenantAsync" /> and by a tenant deregistration (GH-5840),
    ///     which an operator tool runs on each node in turn
    /// </summary>
    public async Task<int> PurgeTenantAsync(string tenantId, CancellationToken token)
    {
        var tenant = ActorIdentity.NormalizeTenant(tenantId);
        if (tenant == null) return 0;

        // GH-6333 / GH-6412 / GH-6416. Every node drops its own copies and their in-memory reminders, and marks the
        // messages it is still running for them, before the rows go. A message that commits after the rows are deleted
        // then takes its reminders back itself. Each node of a deregistration does all of it, so the first one to run
        // already covers the others
        EvictTenantLocally(tenant);

        var answers = await AskEveryPeerAsync<ActorTenantPurgeApplied>(new ApplyActorTenantPurge(tenant),
            $"drop the actors of purged tenant {tenant}", token).ConfigureAwait(false);
        if (UnreachedIn(answers) is { } unreached)
        {
            Runtime.Logger.LogWarning(
                "Purging actor tenant {TenantId}, but node(s) {Nodes} could not be reached and may still hold its actors and reminders in memory until their slots next start",
                tenant, unreached);
        }

        return Store.Enabled ? await Store.DeleteTenantAsync(tenant, token).ConfigureAwait(false) : 0;
    }

    /// <summary>
    ///     GH-6405 / GH-6412. Ask every other live node, all at once, and wait for each one's acknowledgement. Empty outside
    ///     Balanced mode, where this node is the only one. A node that cannot be reached answers null
    /// </summary>
    internal async Task<(WolverineNode Node, TAnswer? Answer)[]> AskEveryPeerAsync<TAnswer>(IAgentCommand command,
        string what, CancellationToken token) where TAnswer : class
    {
        if (Runtime.NodeController == null || Runtime.Options.Durability.Mode != DurabilityMode.Balanced) return [];

        var nodes = await Runtime.Storage.Nodes.LoadAllNodesAsync(token).ConfigureAwait(false);
        var staleTime = Clock.GetUtcNow().Subtract(Runtime.Options.Durability.StaleNodeTimeout);
        var peers = nodes
            .Where(x => x.NodeId != Runtime.Options.UniqueNodeId && x.ControlUri != null && x.LastHealthCheck >= staleTime)
            .ToArray();

        return await Task.WhenAll(peers.Select(async node =>
        {
            try
            {
                var answer = await Runtime.Agents.InvokeAsync<TAnswer>(new NodeDestination(node.NodeId, node.ControlUri!),
                    command, 10.Seconds()).WaitAsync(token).ConfigureAwait(false);
                return (node, answer);
            }
            catch (Exception e) when (!token.IsCancellationRequested)
            {
                Runtime.Logger.LogWarning(e, "Could not ask node {Node} to {What}", node.AssignedNodeNumber, what);
                return (node, (TAnswer?)null);
            }
        })).ConfigureAwait(false);
    }

    /// <summary>
    ///     GH-6405. The assigned numbers of the nodes that could not be reached, or null when every node answered
    /// </summary>
    internal static string? UnreachedIn<TAnswer>((WolverineNode Node, TAnswer? Answer)[] answers) where TAnswer : class
    {
        var unreached = answers.Where(x => x.Answer == null).Select(x => x.Node.AssignedNodeNumber.ToString()).ToArray();
        return unreached.Length == 0 ? null : unreached.Join(", ");
    }

    /// <summary>
    ///     GH-6333. Drop every actor of a tenant from this node's memory, with the reminders its slots hold in memory for
    ///     them, so a purged actor's reminder never comes due again here. Returns how many actors were dropped
    /// </summary>
    public int EvictTenantLocally(string tenantId)
    {
        var tenant = ActorIdentity.NormalizeTenant(tenantId);
        if (tenant == null) return 0;

        var evicted = 0;
        foreach (var slot in AllSlots())
        {
            var activations = slot.Activations
                .Where(x => TryResolve(x.ActorUri, out _, out _, out var actorTenant) && actorTenant == tenant)
                .ToArray();

            // GH-6412. Before the reminders are forgotten: a message already running for one of them may still commit,
            // and must not put its reminders back afterwards
            foreach (var activation in activations) activation.MarkPurged();

            slot.Reminders.RemoveTenant(tenant);

            foreach (var activation in activations)
            {
                activation.Evict();

                // One still busy with a message stays until it finishes. Marked above, that message neither keeps the
                // actor in memory nor registers it again (GH-6416)
                activation.IsRegistered = false;
                slot.TryRemoveIdle(activation, true, evenIfPaused: true);
                evicted++;
            }
        }

        return evicted;
    }
}
