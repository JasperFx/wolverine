using System.Diagnostics;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Batching;
using Wolverine.Runtime.Handlers;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Routing;
using Wolverine.Runtime.Scheduled;
using Wolverine.Runtime.Serialization;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Wolverine.Transports.Sending;
using Wolverine.Transports.Tcp;
using Wolverine.Util;

namespace Wolverine.Runtime;

public partial class WolverineRuntime
{
    private bool _hasStarted;
    private Task? _idleAgentCleanupLoop;

    private readonly TaskCompletionSource _fullyStarted =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Completes once StartAsync has finished everything — transports started, the routing cache
    /// pre-populated — as opposed to <c>_hasStarted</c>, which is deliberately flipped early so
    /// the agent machinery can use a MessageBus during startup. Background work that ROUTES
    /// messages (the recurring-message agent's loop) must await this rather than publish into a
    /// half-started runtime: RoutingFor answers computed before the transports start can come
    /// back empty and are then CACHED for the life of the host.
    /// </summary>
    internal Task FullyStarted => _fullyStarted.Task;

    /// <summary>
    /// Detects whether Wolverine is running in a metadata-only CLI mode (codegen, OpenAPI
    /// generation via GetDocument.Insider) where persistence and transport connectivity
    /// are not required. When detected, lightweight startup settings are applied automatically
    /// so the host can start without needing external databases or message brokers.
    /// </summary>
    private void applyMetadataOnlyModeIfDetected()
    {
        if (Options.LightweightMode) return; // Already applied (e.g., by StartLightweightAsync)

        var isMetadataOnly = DynamicCodeBuilder.WithinCodegenCommand
            || (Environment.GetEnvironmentVariable("ASPNETCORE_HOSTINGSTARTUPASSEMBLIES")
                ?.Contains("GetDocument", StringComparison.OrdinalIgnoreCase) ?? false);

        if (!isMetadataOnly) return;

        applyLightweightMode();
    }

    // GH-6117. The durability mode the application itself asked for, before a lightweight (metadata-only) start
    // replaced it with MediatorOnly. Decides whether describing the routing should show local queues
    private DurabilityMode? _applicationDurabilityMode;

    private void applyLightweightMode()
    {
        _applicationDurabilityMode ??= Options.Durability.Mode;

        Options.ExternalTransportsAreStubbed = true;
        Options.Durability.DurabilityAgentEnabled = false;
        Options.Durability.Mode = DurabilityMode.MediatorOnly;
        Options.LightweightMode = true;
    }

    /// <summary>
    /// GH-6117. A lightweight start (describe, describe-routing, codegen) runs no transports, so the local queues
    /// were never assigned to the message types they handle and every locally handled message described as "no
    /// routes". When the application itself runs local queues (Balanced or Solo), assign them here, exactly as a
    /// real start does, without starting a listener or a sending agent
    /// </summary>
    private void discoverLocalQueuesForLightweightDescription()
    {
        if (!Options.LightweightMode) return;

        if (_applicationDurabilityMode == DurabilityMode.ServerlessWithOutbox)
        {
            describeDurabilityPassInbox();
            return;
        }

        if (_applicationDurabilityMode is not (DurabilityMode.Balanced or DurabilityMode.Solo)) return;

        discoverListenersFromConventions();

        // Endpoint policies such as UseDurableLocalQueues() apply when an endpoint compiles, which a real start
        // does as the transports initialize. Without this the queues just assigned describe with their defaults
        foreach (var queue in Options.LocalRouting.AllQueues())
        {
            queue.Compile(this);
        }
    }

    /// <summary>
    /// GH-6122. Under <see cref="DurabilityMode.ServerlessWithOutbox" /> there are no local queues at run time, and a
    /// locally handled message routes to the durability pass inbox. A lightweight start never reached that branch, so
    /// every such message described as "no routes". Do what the real start does to routing -- read the local queue
    /// configuration, remove the local transport, turn the local routing convention off, and put a pass inbox in
    /// place -- but with an inbox that only describes: it reads no message store, is never stored as a sending agent,
    /// and refuses to send
    /// </summary>
    private void describeDurabilityPassInbox()
    {
        var localTransport = Options.Transports.ForScheme(TransportConstants.Local) as LocalTransport;
        var routesHandledMessageTypes = !Options.LocalRoutingConventionDisabled;

        Options.Transports.RemoveLocal();
        Options.Policies.DisableConventionalLocalRouting();

        PassInbox = new DurabilityPassInbox(this, localTransport, routesHandledMessageTypes, describeOnly: true);

        clearAllRouting();
    }

    // GH-4902. When nothing was set explicitly and every message store prefers the same envelope id layout --
    // SQL Server-ordered ids when SQL Server is the only message storage -- use it
    private void applyStorePreferredEnvelopeIdGeneration()
    {
        if (Options.EnvelopeIdGenerationIsExplicit) return;

        var agreed = MessageStoreCollection.AgreedEnvelopeIdGeneration(_stores.Value.AllStores());
        if (agreed is not { } generation || generation == Options.EnvelopeIdGeneration) return;

        Options.UseStorePreferredEnvelopeIdGeneration(generation);
        Envelope.IdGenerator = IdGeneratorFor(generation);

        Logger.LogInformation(
            "Every message store in this application prefers EnvelopeIdGeneration.{Generation}, so Wolverine is using it for envelope ids. Set WolverineOptions.EnvelopeIdGeneration explicitly to choose otherwise",
            generation);
    }

    /// <summary>
    /// GH-5148. Bring the runtime to the point <see cref="StartAsync"/> reaches just before the message
    /// stores are built — the metadata-only (codegen / OpenAPI tool) check, the async extensions and the
    /// named connection strings, in that order — for a startup validator that runs ahead of every hosted
    /// service. Each step is idempotent, so <see cref="StartAsync"/> repeating them later is a no-op.
    /// Returns false when the runtime is in lightweight / metadata-only mode and should not be touching
    /// any database at all.
    /// </summary>
    internal async Task<bool> PrepareForStartupValidationAsync()
    {
        applyMetadataOnlyModeIfDetected();
        if (Options.LightweightMode) return false;

        await ApplyAsyncExtensions();
        ApplyNamedConnectionStrings();

        return true;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Make this idempotent because the AddResourceSetupOnStartup() can cause it to bootstrap twice
        if (_hasStarted) return;

        rememberShutdownWindow();

        // Auto-detect codegen and OpenAPI generation tools; suppress persistence/transport init
        applyMetadataOnlyModeIfDetected();

        try
        {
            Logger.LogInformation("Starting Wolverine messaging for application assembly {Assembly}",
                Options.ApplicationAssembly!.GetName());

            // GH-3521: surface the RememberedApplicationAssembly first-host-wins pin loudly. Buffered during
            // options configuration (no logger existed yet) and emitted here so a silently-inherited scanned
            // assembly in a multi-host test process is observable instead of a downstream "No routes" mystery.
            if (Options.ApplicationAssemblyReuseWarning is { } assemblyWarning)
            {
                Logger.LogWarning(assemblyWarning);
            }

            logCodeGenerationConfiguration();

            await ApplyAsyncExtensions();

            // GH-4527 / GH-5126. Fail the deploy here, naming every missing connection string at once, before
            // the message store initializes or migrates and before any transport connects -- rather than one
            // missing name at a time from inside whichever DI factory happens to be resolved first. Then hand
            // each resolved value to the transport or store that asked for it by name. Runs after the async
            // extensions because those may register more named connections.
            ApplyNamedConnectionStrings();

            // GH-5601. A workload combination this node cannot honor, refused before the store initializes or any
            // transport connects. After the async extensions, which may set the durability mode.
            // A lightweight run (codegen, describe, OpenAPI) only reads metadata and joins no cluster.
            if (!Options.LightweightMode)
            {
                // GH-6242. A command started beside the running Balanced application joins with no workloads
                Options.Durability.ApplyStartedBesideTheRunningApplication();
                Options.Durability.ValidateWorkloads(Logger);

                // GH-6562. An inline send timeout a durability pass could outrun, refused before anything is sent
                Options.Durability.ValidateInlineSendTimeout();
                Options.WarnIfDeafToAgentCommands(Logger);
            }

            // Run after async extensions (which may mutate the options) and
            // before any listener is started so an early-arriving message
            // can't race the publish.
            EnvelopeSerializer.Limits = new EnvelopeReaderLimits(
                MaxBatchSize: Options.MaxIncomingEnvelopeBatchSize,
                MaxDataSize: Options.MaxIncomingEnvelopeDataSize,
                MaxHeaderCount: Options.MaxIncomingEnvelopeHeaderCount);
            WireProtocol.MaxFrameSize = Options.MaxIncomingTcpFrameSize;

            await _stores.Value.InitializeAsync();

            // GH-4902. Before any listener or agent can create an envelope
            applyStorePreferredEnvelopeIdGeneration();

            // AlwaysMakeScheduledMessagesDurable opts every non-durable scheduled send onto
            // the message store inbox; if no store is configured, we silently fall through
            // to in-process scheduling (lost on restart) — defeating the policy. Surface
            // this as a startup warning so a misconfiguration is observable rather than a
            // silent durability gap.
            // GH-5519: only for an explicit opt-in. The policy is on by default since 7.0, and without a store the
            // default deliberately changes nothing.
            if (Options.Durability.AlwaysMakeScheduledMessagesDurableExplicitly && Storage is NullMessageStore)
            {
                Logger.LogWarning(
                    "Policies.AlwaysMakeScheduledMessagesDurable() is set but no message store is configured. " +
                    "Scheduled messages will continue to use in-process scheduling and will be lost on restart. " +
                    "Configure a message store (e.g. PersistMessagesWithPostgresql) to make the policy effective.");
            }

            // GH-3959: capacity-aware assignment has no default load monitor, on purpose. A node that
            // advertises nothing is treated by the leader as having unlimited headroom, so falling back
            // to "no monitor" here would turn the feature on and then quietly make this node the
            // cluster's preferred placement target -- the opposite of what was asked for. Refuse at
            // startup instead, where the person can still do something about it.
            if (Options.Durability.CapacityAwareAssignment && Options.Durability.NodeLoadMonitor == null)
            {
                throw new InvalidOperationException(
                    $"{nameof(DurabilitySettings.CapacityAwareAssignment)} is enabled but no " +
                    $"{nameof(DurabilitySettings.NodeLoadMonitor)} was supplied. Capacity-aware assignment " +
                    "needs a way to sample this node's load, and there is no default because what 'load' " +
                    $"means depends on the application. Assign an {nameof(INodeLoadMonitor)} -- " +
                    $"{nameof(MemoryPressureLoadMonitor)} covers the memory case -- or set " +
                    $"{nameof(DurabilitySettings.CapacityAwareAssignment)} back to false.");
            }

            // GH-4593: a monitor is not enough -- the reading has to survive the round trip through the
            // message store, and before this every store but PostgreSQL dropped it on the floor. A node
            // that advertises nothing counts as having unlimited headroom, so the feature does not merely
            // fail to help there, it makes every node look equally idle. Warn rather than refuse: the
            // cluster still works, just without the capacity input, and refusing would break an
            // application that turned the flag on against a store that has since been implemented.
            if (Options.Durability.CapacityAwareAssignment && !Storage.Nodes.AdvertisesNodeLoad)
            {
                Logger.LogWarning(
                    "{Setting} is enabled and a {Monitor} is configured, but the message store in use ({Store}) does not persist a node's load reading. Every node will advertise nothing, which the leader reads as unlimited headroom, so agent placement will ignore capacity entirely. See {Issue}.",
                    nameof(DurabilitySettings.CapacityAwareAssignment), nameof(INodeLoadMonitor),
                    Storage.GetType().Name, "https://github.com/JasperFx/wolverine/issues/4593");
            }

            if (Options.Schedules.Any())
            {
                // "Silently never fires" is not a degradation, it is a refusal: these modes run no
                // agents at all, so a registered schedule would be accepted and then simply never
                // happen — the exact class of quiet failure the recurring feature exists to avoid.
                // A lightweight run (codegen, describe, OpenAPI generation) is exempt: Wolverine forced
                // MediatorOnly on it, not the application, and it never runs the schedules anyway.
                if (!Options.LightweightMode && Options.Durability.Mode is DurabilityMode.Serverless or DurabilityMode.ServerlessWithOutbox or DurabilityMode.MediatorOnly)
                {
                    var names = Options.Schedules.Select(x => x.Name).Join(", ");
                    throw new InvalidOperationException(
                        $"Recurring messages are registered ({names}) but Durability.Mode is " +
                        $"{Options.Durability.Mode}, which runs no agents — the schedules would never " +
                        "fire. Remove the registrations from this host, or run it in Solo or Balanced mode.");
                }

                // No message store is a SUPPORTED mode, not a refusal: the agent runs on the
                // in-memory scheduled model. What degrades — and is deliberately named here rather
                // than discovered in production — is (a) an occurrence inside a restart window is
                // lost (the schedule itself survives; the agent re-establishes the next occurrence
                // from the registrations) and (b) there is no store-backed deduplication, so an
                // agent restart can double-fire an occurrence where a native broker id does not
                // cover it.
                if (Storage is NullMessageStore)
                {
                    Logger.LogWarning(
                        "Recurring messages are registered but no message store is configured, so they run " +
                        "on the in-memory scheduled model: an occurrence inside a restart window is lost, " +
                        "and occurrence deduplication is unavailable. Configure a message store to make " +
                        "recurring messages durable.");
                }
                else if (Storage.Deduplication.Enabled == false)
                {
                    Logger.LogWarning(
                        "Recurring messages are registered but the configured message store does not " +
                        "support logical message deduplication, so an agent restart or failover can " +
                        "publish the same occurrence twice.");
                }
            }

            if (!Options.ExternalTransportsAreStubbed)
            {
                foreach (var configuresRuntime in Options.Transports.OfType<ITransportConfiguresRuntime>().ToArray())
                {
                    await configuresRuntime.ConfigureAsync(this);
                }
            }

            // Build up the message handlers
            Handlers.Compile(Options, _container);

            // GH-6255. The actor types among the handlers, refused here if anything about them cannot run as an actor,
            // and before any listener or agent can start
            Actors = Options.Actors?.Build(this, _container) ?? Wolverine.Actors.ActorStartup.RefuseActorTypesWithoutActors(Options);

            // GH-5138. A BatchMessagesOf<T>() batch is a member of T's handler group. When T has handler chains of its
            // own, the batch gets a local queue of its own next to theirs. Done before the messaging transports start so
            // the new queue still receives the durable/local-queue endpoint policies.
            Handlers.BindBatchQueues(Options.Transports.GetOrCreate<LocalTransport>());

            // Apply BatchMessagesOf<T>(b => b.ProbeIndividuallyAfter(N)) as a failure rule on the batch
            // handler chain. GH-3289.
            applyBatchProbePolicies();

            // Point each batch at the partitioned topology its element type already belongs to, so
            // the assembled batch is sequenced against the unbatched handlers for its group id
            // rather than racing them on a separate queue. GH-3867. Must run before the transports
            // start so the chosen slot endpoints can still be flagged for an unbounded execution
            // block.
            resolveBatchExecutionTopologies();

            // GH-3973. Follow-up to GH-3867: say out loud when the batch could NOT be sequenced
            // against its unbatched siblings, because that leaves two concurrent writers and the
            // silent version of that is the bug. Must run AFTER resolveBatchExecutionTopologies,
            // which is what decides whether a topology was found.
            warnOrAssertUnsequencedBatchExecution();

            // GH-4151. Last of the chain-shaping steps, so every chain that will ever exist -- including the
            // batch chains just moved above -- is checked. In TypeLoadMode.Static a missing pre-built type
            // used to surface on the first message of that type, from inside executor construction where no
            // failure policy can reach it. Fail the deploy here instead, before storage migration or any
            // listener starts.
            Handlers.AssertPreBuiltTypesExist(Options);

            // GH-6419. And the same check for the chain collections Wolverine.Http and friends map outside of
            // this method, at the same point, for the same reason
            runPreBuiltTypeChecks();

            // GH-4527: missing named connection strings were already reported by ApplyNamedConnectionStrings()
            // at the top of startup, before the message store initialized.

            // Pre-populate the message-type-name cache so the per-message ToMessageTypeName()
            // hot path inside Envelope construction never pays the first-occurrence reflection
            // cost (attribute reads, interface walks, generic-type pretty-printing).
            // See issue #1577 (cold-start optimizations).
            Wolverine.Util.WolverineMessageNaming.PrepopulateCache(Handlers.AllMessageTypes());

            await tryMigrateStorage();

            // GH-6946. Every node has to agree on where an actor lives. After the storage exists, before any slot starts
            if (Actors != null && !Options.LightweightMode &&
                Options.Durability.Mode is DurabilityMode.Solo or DurabilityMode.Balanced)
            {
                await Actors.RunStartupChecksAsync(Cancellation);
            }

            // Has to be done before initializing the storage
            Handlers.AddMessageHandler(typeof(IAgentCommand), new AgentCommandHandler(this));
            
            
            if (Options.Durability.DurabilityAgentEnabled)
            {
                foreach (var store in await _stores.Value.FindAllAsync())
                {
                    store.Initialize(this);
                }
            }

            // Subscribe to the host shutdown signal the moment SIGTERM/ApplicationStopping fires, rather than waiting
            // until our IHostedService.StopAsync is called (which may be delayed by other hosted services)
            // GH-6925: before this node joins the cluster, so a signal that comes during startup is not missed
            try
            {
                var lifetime = _container.Services.GetService(typeof(IHostApplicationLifetime)) as IHostApplicationLifetime;
                lifetime?.ApplicationStopping.Register(OnApplicationStopping);
            }
            catch (Exception e)
            {
                Logger.LogDebug(e, "Could not subscribe to IHostApplicationLifetime.ApplicationStopping");
            }

            // This MUST be done before the messaging transports are started up
            _hasStarted = true; // Have to do this before you can use MessageBus
            await startAgentsAsync();

            switch (Options.Durability.Mode)
            {
                case DurabilityMode.Balanced:
                    await loadAgentRestrictionsAsync();

                    // GH-4734. Claim the node row, and with it this node's real assigned node number, BEFORE
                    // any listener can start stamping owner_id on inbox rows with it. Done after the
                    // transports, a node starting on a queue backlog claimed that backlog under the
                    // per-process default node number -- a number in no node table -- and the orphaned
                    // message sweep then released it as belonging to a departed node and ran it again.
                    // GH-6927. But the row advertises this node's control endpoint, so a broker control queue has to
                    // exist first: a StartAgent sent to it before then was dropped, and the agent ran nowhere until
                    // the leader's stall timeout. Declaring a queue starts no listener, so GH-4734 still holds
                    await provisionNodeControlEndpointAsync();
                    await registerLocalNodeAsync();

                    await startMessagingTransportsAsync();
                    await startDurableScheduledJobs();
                    startInMemoryScheduledJobs();
                    await startNodeAgentWorkflowAsync();
                    _idleAgentCleanupLoop = Task.Run(executeIdleSendingAgentCleanup, Cancellation);
                    break;
                case DurabilityMode.Solo:
                    // Solo has always registered before the transports start, from inside startAgentsAsync
                    // above -- see NodeAgentController.StartSoloModeAsync
                    await startMessagingTransportsAsync();
                    await startDurableScheduledJobs();
                    startInMemoryScheduledJobs();
                    _idleAgentCleanupLoop = Task.Run(executeIdleSendingAgentCleanup, Cancellation);
                    break;

                case DurabilityMode.Serverless:
                    Options.Transports.RemoveLocal();
                    Options.Policies.DisableConventionalLocalRouting();
                    // Normally already registered by the WolverineRuntime constructor, ahead of resource setup
                    var inlinePolicy = Options.Transports.EndpointPolicies.OfType<ServerlessEndpointsMustBeInlinePolicy>()
                        .FirstOrDefault();
                    if (inlinePolicy == null)
                    {
                        inlinePolicy = new ServerlessEndpointsMustBeInlinePolicy();
                        Options.Policies.Add(inlinePolicy);
                    }

                    await startMessagingTransportsAsync();

                    // GH-5016. Endpoint policies run lazily inside Endpoint.Compile(), so compile every
                    // known endpoint now to collect every durable endpoint the policy downgraded, then say
                    // so ONCE rather than once per endpoint
                    foreach (var endpoint in Options.Transports.AllEndpoints()) endpoint.Compile(this);
                    inlinePolicy.WarnAboutDowngradedDurableEndpoints(Logger);
                    break;

                case DurabilityMode.ServerlessWithOutbox:
                    // GH-5046. Read what the application configured for local queues before they are removed
                    var localTransport = Options.Transports.ForScheme(TransportConstants.Local) as LocalTransport;
                    var routesHandledMessageTypes = !Options.LocalRoutingConventionDisabled;

                    Options.Transports.RemoveLocal();
                    Options.Policies.DisableConventionalLocalRouting();
                    // Normally already registered by the WolverineRuntime constructor, ahead of resource setup
                    if (!Options.Transports.EndpointPolicies.OfType<ServerlessWithOutboxEndpointsPolicy>().Any())
                    {
                        Options.Policies.Add(new ServerlessWithOutboxEndpointsPolicy());
                    }

                    // Before anything can route: locally handled and scheduled messages go to the inbox for a pass
                    await startDurabilityPassInboxAsync(localTransport, routesHandledMessageTypes);

                    await startMessagingTransportsAsync();
                    break;

                case DurabilityMode.MediatorOnly:
                    discoverLocalQueuesForLightweightDescription();
                    break;
            }

            // GH-4734: reported after the mode switch rather than before it. In Balanced mode the number this
            // used to print was the per-process default, not the one the node had been assigned -- the
            // registration that produces the real one had not run yet. Which is the bug this moved: the
            // listeners had not run yet either, and they were about to stamp that same provisional number
            // onto every inbox row they claimed.
            if (Options.Durability.AssignedNodeNumber == 0)
            {
                throw new InvalidOperationException(
                    "This Wolverine node was not able to create a non-zero assigned node number");
            }

            Logger.LogInformation("Wolverine assigned node id for envelope persistence is {NodeNumber}",
                Options.Durability.AssignedNodeNumber);

            // Pre-populate the per-message-type router cache so the per-message
            // RoutingFor() hot path never pays the first-occurrence router
            // construction (a reflective generic close until GH-4848; a plain
            // constructor call since). Must happen AFTER the messaging transports start (so external-
            // transport route sources can resolve their endpoints), but
            // before RuntimeIsFullyStarted observers run. AOT pillar follow-up
            // #2769 (Option A).
            //
            // Skip in MediatorOnly and Serverless modes:
            //   - MediatorOnly: no messaging happens through this runtime, so
            //     RoutingFor() is never called in steady state. Pre-populating
            //     would lazily instantiate local sending agents (the
            //     LocalRoutingMessageSource resolves Endpoint.Agent as a side
            //     effect of building a route), violating the mode's "no
            //     transports" contract.
            //   - Serverless: RemoveLocal() above stripped the local transport,
            //     but MessageRouterBase's ctor unconditionally calls
            //     GetOrBuildSendingAgent(TransportConstants.DurableLocalUri)
            //     for scheduled-envelope fallback, which now throws
            //     UnknownTransportException. Skipping the pre-population avoids
            //     materializing routers we don't need in this mode; per-type
            //     RoutingFor() on the cold path still works because callers
            //     either target external endpoints directly or never invoke
            //     routing for local-only types.
            //
            // TODO: a follow-up could make MessageRouterBase's LocalDurableQueue
            // lazy / nullable so Serverless apps reclaim the AOT cold-start win.
            var mode = Options.Durability.Mode;
            if (mode is not (DurabilityMode.MediatorOnly or DurabilityMode.Serverless or DurabilityMode.ServerlessWithOutbox))
            {
                PrepopulateRoutingCache(Handlers.AllMessageTypes());

                // GH-5553: routing is known now, so a saga stops asking for faults the application already routes to itself
                Options.HandlerGraph.DropFaultRepliesTheApplicationAlreadySubscribesTo(this);
            }

            // GH-6575. Checks that need the message routing, such as Wolverine.Http's deferral of a request to a durable
            // local queue. Before the runtime reports itself started, so a failed check fails the start
            runChecksAfterRoutingIsKnown();
            // GH-6566. After routing, which is what says which message types are serialized and with what. Static mode with
            // reflection-based System.Text.Json off only
            assertJsonTypeInfo(routesArePrepopulated: mode is not (DurabilityMode.MediatorOnly or DurabilityMode.Serverless
                or DurabilityMode.ServerlessWithOutbox));

            await Observer.RuntimeIsFullyStarted();
            _hasStarted = true;
            _fullyStarted.TrySetResult();

            // GH-6256. Declared, well-known actors whose registry row is absent are started once, whichever node gets there
            // first. Not in a lightweight run, which only reads metadata
            if (Actors != null && !Options.LightweightMode && mode is DurabilityMode.Solo or DurabilityMode.Balanced)
            {
                await Actors.DeclareWellKnownActorsAsync(Cancellation);
            }

            // GH-5671. Opt-in, and in the background so a slow or unreachable store never delays startup
            if (Options.Durability.WarnAboutUnknownStoredMessageTypes && !Options.LightweightMode)
            {
                UnknownStoredMessageTypeCheck = Task.Run(warnAboutUnknownStoredMessageTypesAsync, Cancellation);
            }

            // GH-5723: created after everything the startup built, so the container disposes it before any of them
            _container.Services.GetService(typeof(StopWolverineBeforeItsServicesAreDisposed));

            // Freeze fault-publishing policy so per-type overrides cannot be silently
            // mutated from runtime code after host startup completes. All bootstrap
            // callbacks (UseWolverine + per-type PublishFault calls) have run by now.
            Options.FaultPublishing.Freeze();
        }
        catch (Exception? e)
        {
            MessageTracking.LogException(e, message: "Failed to start the Wolverine messaging");
            throw;
        }
    }

    internal void OnApplicationStopping()
    {
        Logger.LogInformation("Application stopping signal received");

        // GH-6925: other hosted services may take a while to stop before this one gets its turn, and this node still
        // runs everything it has
        _stopSignalReceived = true;
        _ = beginLeavingCluster();
    }

    /// <summary>
    /// GH-4527. Validate every connection string this application asked for by name in ONE pass, before
    /// storage migration and before any transport connects, and throw once naming all of them.
    ///
    /// <para>
    /// Previously each name was checked lazily inside the DI factory that consumed it, so the failure arrived
    /// one name at a time -- after persistence had already migrated and any earlier transport had already
    /// connected -- and the message named the key and nothing else. The dominant cause is Aspire wiring (a
    /// resource never added in the AppHost, or added and never referenced from the project), which is what
    /// the thrown message now spells out.
    /// </para>
    /// </summary>
    private bool _namedConnectionStringsApplied;

    /// <summary>
    /// GH-5126. Validate every named connection string (see <see cref="assertNamedConnectionStringsExist"/>),
    /// then push each resolved value registered through
    /// <c>NamedConnectionStringExtensions.ApplyNamedConnectionString</c> into whatever asked for it.
    /// Idempotent: host startup and the <c>resources</c> commands both call it, and either may come first.
    /// </summary>
    internal void ApplyNamedConnectionStrings()
    {
        if (_namedConnectionStringsApplied) return;

        lock (_namedConnectionStringsLock)
        {
            if (_namedConnectionStringsApplied) return;
            applyNamedConnectionStrings();
        }
    }

    private readonly object _namedConnectionStringsLock = new();

    private void applyNamedConnectionStrings()
    {

        assertNamedConnectionStringsExist();

        if (Options.NamedConnectionStringBindings.Any())
        {
            // Without IConfiguration there is nothing to resolve against, and a transport configured only by
            // name has no other way to find its broker, so this is a failure rather than a silent skip.
            var configuration = Services.GetService<IConfiguration>()
                                ?? throw new MissingNamedConnectionStringsException(
                                    Options.NamedConnectionStringBindings.Select(x => x.Dependency).Distinct().ToArray(),
                                    []);

            foreach (var binding in Options.NamedConnectionStringBindings)
            {
                var value = configuration.GetConnectionString(binding.Dependency.Name);
                if (value.IsEmpty()) throw binding.Dependency.MissingException(configuration);

                binding.Apply(value!);
            }
        }

        _namedConnectionStringsApplied = true;
    }

    private void assertNamedConnectionStringsExist()
    {
        if (!Options.NamedConfigurationDependencies.Any()) return;

        // A host assembled without IConfiguration at all -- some test hosts, some embedded scenarios -- has
        // nothing to validate against. The consuming factory still throws on its own in that case, so nothing
        // is being let through silently here.
        var configuration = Services.GetService<IConfiguration>();
        if (configuration == null) return;

        var missing = Options.NamedConfigurationDependencies
            .Where(x => configuration.GetConnectionString(x.Name).IsEmpty())
            .ToArray();

        if (!missing.Any()) return;

        // Keys only, never values -- a connection string is a credential.
        var configured = configuration.GetSection("ConnectionStrings").GetChildren()
            .Select(x => x.Key)
            .OrderBy(x => x)
            .ToArray();

        throw new MissingNamedConnectionStringsException(missing, configured);
    }

    private bool _hasMigratedStorage;

    private async Task tryMigrateStorage()
    {
        if (_hasMigratedStorage) return;
        
        if (!Options.Durability.DurabilityAgentEnabled) return;
        
        if (Options.AutoBuildMessageStorageOnStartup != AutoCreate.None && Storage is not NullMessageStore)
        {
            try
            {
                await _stores.Value.MigrateAsync();
            }
            catch (Exception e) when (Options.ResourceMigrationFailureMode == ResourceMigrationFailureMode.ContinueOnFailures)
            {
                // e.g. a replica that lost the migration lock during a rolling deploy. Log and keep
                // starting up rather than crash-looping. See GH-3130.
                Logger.LogError(e,
                    "Failed to migrate Wolverine message storage on startup. Continuing startup anyway because ResourceMigrationFailureMode is ContinueOnFailures.");
            }
        }
        else if (Storage is not NullMessageStore)
        {
            Logger.LogInformation(
                "Skipping automatic message storage migration on startup because AutoBuildMessageStorageOnStartup is None. The message storage must have been provisioned ahead of time, e.g. with 'resources setup' / IHost.SetupResources()");

            // None is a claim that something else provisioned the storage, so verify the claim here rather
            // than letting the first agent or listener to touch a missing table fail with a bare "relation
            // does not exist" from somewhere much further into startup - which names neither the storage
            // nor the setup step that was skipped. Same failure policy as the migration above, so a rolling
            // deploy that deliberately tolerates a replica starting ahead of its provisioning step still
            // can. Stores that cannot introspect their own schema no-op this (IMessageStoreAdmin default).
            //
            // GH-4166: this asks only whether the storage EXISTS. It deliberately does not run the full
            // Weasel schema diff -- that is the very work AutoCreate.None is set to avoid, and doing it
            // here timed out startup on small Azure SQL tiers in 6.30.0/6.30.1. Drift is likewise not a
            // startup failure: None means something else owns this schema.
            //
            // The whole collection rather than Storage alone, so that it covers what MigrateAsync above
            // covers: an ancillary store whose schema was never provisioned would otherwise go unchecked and
            // fail whenever something first used it.
            try
            {
                await _stores.Value.AssertStorageProvisionedAsync(Cancellation);
            }
            catch (Exception e) when (Options.ResourceMigrationFailureMode ==
                                      ResourceMigrationFailureMode.ContinueOnFailures)
            {
                Logger.LogError(e,
                    "The Wolverine message storage is missing or out of date and AutoBuildMessageStorageOnStartup is None. Continuing startup anyway because ResourceMigrationFailureMode is ContinueOnFailures.");
            }
        }

        _hasMigratedStorage = true;
    }

    private bool _hasAppliedAsyncExtensions = false;
    internal async Task ApplyAsyncExtensions()
    {
        if (_hasAppliedAsyncExtensions) return;

        // GH-6117. An async extension may choose the durability mode. In a lightweight start, let it see and change the
        // application's own mode rather than the MediatorOnly the lightweight start forced, keep what it chose for
        // describing the routing, and force MediatorOnly again: a lightweight start never runs agents or transports
        var lightweightStart = Options.LightweightMode && _applicationDurabilityMode.HasValue;
        if (lightweightStart)
        {
            Options.Durability.Mode = _applicationDurabilityMode!.Value;
        }

        try
        {
            var asyncExtensions = _container.GetAllInstances<IAsyncWolverineExtension>();
            foreach (var extension in asyncExtensions)
            {
                await extension.Configure(Options);
            }
        }
        finally
        {
            if (lightweightStart)
            {
                _applicationDurabilityMode = Options.Durability.Mode;
                Options.Durability.Mode = DurabilityMode.MediatorOnly;
            }
        }

        _hasAppliedAsyncExtensions = true;
    }

    public void WarnIfAnyAsyncExtensions()
    {
        if (!_hasAppliedAsyncExtensions && _container.HasRegistrationFor(typeof(IAsyncWolverineExtension)))
        {
            Logger.LogInformation($"This application has asynchronous Wolverine extensions registered, but they have not been applied yet. You may want to call IServiceCollection.{nameof(ApplyAsyncExtensions)}() before configuring Wolverine.HTTP");
        }
    }

    private void logCodeGenerationConfiguration()
    {
        if (Options.ProductionCodeGenerationSkippedForTestRunner)
        {
            Logger.LogInformation(
                "This process has a test framework loaded, so Wolverine left the Production profile's code generation at JasperFx's default (TypeLoadMode.Dynamic) instead of applying the 7.0 default of TypeLoadMode.Static with pre-generated types (GH-5523). Outside a test host, a Production application loads pre-generated code.");
        }

        switch (Options.CodeGeneration.TypeLoadMode)
        {
            case TypeLoadMode.Dynamic:
                // Core WolverineFx no longer ships the Roslyn runtime compiler (#2876). Dynamic mode
                // always compiles handler/middleware dispatch at runtime, so it requires an
                // IAssemblyGenerator — auto-registered by referencing WolverineFx.RuntimeCompilation,
                // or via an explicit opts.UseRuntimeCompilation(). Fail fast with guidance if absent.
                if (!_container.HasRegistrationFor(typeof(IAssemblyGenerator)))
                {
                    throw new InvalidOperationException(
                        "Wolverine is running in TypeLoadMode.Dynamic, which compiles handler/middleware code at runtime, " +
                        "but no IAssemblyGenerator (Roslyn) is registered. Core WolverineFx no longer ships the runtime compiler. " +
                        "Either add the 'WolverineFx.RuntimeCompilation' NuGet package (it auto-registers when referenced, or call " +
                        "opts.UseRuntimeCompilation() in UseWolverine(...)), or pre-generate code with 'dotnet run -- codegen write' " +
                        "and set opts.CodeGeneration.TypeLoadMode = TypeLoadMode.Static. " +
                        "See https://wolverinefx.net/guide/codegen.html (GH-2876).");
                }

                Logger.LogInformation(
                    $"The Wolverine code generation mode is {nameof(TypeLoadMode.Dynamic)}. This is suitable for development, but you may want to opt into other options for production usage to reduce start up time and resource utilization.");
                Logger.LogInformation("See https://wolverine.netlify.app/guide/codegen.html for more information");
                break;

            case TypeLoadMode.Auto:
                Logger.LogInformation(
                    $"The Wolverine code generation mode is {nameof(TypeLoadMode.Auto)} with pre-generated types being loaded from {Options.CodeGeneration.ApplicationAssembly.FullName}.");
                Logger.LogInformation("See https://wolverine.netlify.app/guide/codegen.html for more information");
                break;

            case TypeLoadMode.Static:
                Logger.LogInformation(
                    $"The Wolverine code generation mode is {nameof(TypeLoadMode.Static)} with pre-generated types being loaded from {Options.CodeGeneration.ApplicationAssembly.FullName}.");
                Logger.LogInformation(
                    "See https://wolverine.netlify.app/guide/codegen.html for more information about debugging static type loading issues with Wolverine");
                break;
        }
    }

    public StopMode StopMode { get; set; } = StopMode.Normal;
    
    /// <summary>
    ///     Shut Wolverine down. Single-entry and joinable: the first caller drives the shutdown and every
    ///     later caller gets a task that completes when THAT shutdown has finished.
    /// </summary>
    /// <remarks>
    ///     Both IHostedService.StopAsync and IAsyncDisposable.DisposeAsync route in here. The claim has to
    ///     happen before the first await: this used to read a "have I stopped" flag, await the agent
    ///     cancellation, and only then set the flag, so two callers could each see "not stopped", pass the
    ///     guard, and run this whole method concurrently. Nothing below is written for that --
    ///     teardownAgentsAsync in particular nulls the fields it has just disposed, so the second pass
    ///     found them cleared and threw NullReferenceException out of IHost.StopAsync instead of quietly
    ///     no-opping.
    /// </remarks>
    public Task StopAsync(CancellationToken cancellationToken)
    {
        if (DynamicCodeBuilder.WithinCodegenCommand)
        {
            // Don't do anything here, and leave the runtime unclaimed for a later real shutdown
            return Task.CompletedTask;
        }

        var inFlight = Volatile.Read(ref _stopped);
        if (inFlight != null)
        {
            return inFlight;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        inFlight = Interlocked.CompareExchange(ref _stopped, completion.Task, null);
        if (inFlight != null)
        {
            return inFlight;
        }

        return runShutdownAsync(completion, cancellationToken);
    }

    private async Task runShutdownAsync(TaskCompletionSource completion, CancellationToken cancellationToken)
    {
        try
        {
            await shutdownAsync(cancellationToken);
        }
        finally
        {
            // GH-7021. Normally stopped already, just before the node row is deleted
            await stopHeartbeatWhileStoppingAsync();

            // Joiners are waiting to know the shutdown has finished, not to be told a second time about
            // a failure that was already reported to whoever drove it -- disposal is a joiner, and
            // turning one failed stop into a failed Dispose() as well helps nobody.
            completion.TrySetResult();
        }
    }

    private async Task shutdownAsync(CancellationToken cancellationToken)
    {
        var timeForSenders = DurabilitySettings.DrainTimeout;

        // GH-6925. While everything still runs, so an agent is only down for its own move
#pragma warning disable VSTHRD003 // Started on the stop signal, and never throws
        await beginLeavingCluster();
#pragma warning restore VSTHRD003

        // GH-5257. Before the endpoints drain, so a retry cooldown still in progress gives up its wait
        await _stopping.CancelAsync();

        await _agentCancellation.CancelAsync();

        // GH-5235. Stop the metrics sweep and wait out any query it has in flight before
        // anything below can dispose a store or the data source behind it
        await PersistenceMetricsSweeper.StopAsync(this);

        // GH-7021. Before the health checks are latched: this node is alive until it has drained, and its peers must not
        // eject it and run its messages a second time while a handler here still runs
        keepHeartbeatWhileStopping();

        // Latch health checks ASAP
        DisableHealthChecks();

        _idleAgentCleanupLoop?.SafeDispose();

        if (StopMode == StopMode.Normal)
        {
            // Step 1: Drain endpoints — each listener is stopped, its receiver latched,
            // then in-flight handlers are drained. Receivers are not latched up front,
            // since messages might be unnecessarily deferred before listeners are stopped.
            await _endpoints.DrainAsync();

            if (_accumulator.IsValueCreated)
            {
                await _accumulator.Value.DrainAsync();
            }

            // After everything that handles messages, because a handler sends messages until it ends. Before the stores
            // release what this node owns, so that a durable sender goes on for no longer than it has to after that
            timeForSenders = await drainSendersAsync(timeForSenders, cancellationToken);
        }

        if (_stores.IsValueCreated && StopMode == StopMode.Normal)
        {
            try
            {
                await _stores.Value.DrainAsync();
            }
            catch (OperationCanceledException)
            {
                // Best-effort drain. TaskCanceledException is the common shape, but
                // some ADO.NET drivers (Npgsql, MySqlConnector) raise a plain
                // OperationCanceledException when the host's shutdown timeout fires
                // mid-command — catch the parent so we cover both.
            }

            // GH-6435. Before the release below: the rows of handlers still running past DrainTimeout must not be
            // handed to another node while they run here
            await holdRowsStillRunningPastShutdownAsync();

            try
            {
                // Release any ownership on the way out. Do this *after* draining endpoints
                // so in-flight messages complete before their ownership is released.
                await _stores.Value.ReleaseAllOwnershipAsync(DurabilitySettings.AssignedNodeNumber);
            }
            catch (ObjectDisposedException)
            {
                // This could happen if DisposeAsync() is called before StopAsync()
            }
            catch (OperationCanceledException)
            {
                // Best-effort cleanup — when the host's shutdown timeout fires (or the
                // caller passes an already-cancelled token through Host.StopAsync),
                // every persistence command picks up the cancellation and the SQL
                // driver throws OperationCanceledException. Swallow it: any envelopes
                // left as owner_id = node_id will be reclaimed by the durability
                // agent's recovery polling on the next live node, so dropping the
                // release here is functionally safe and avoids surfacing a normal
                // shutdown race as a test/run failure. Same reasoning as GH-2671.
            }
        }

        if (StopMode == StopMode.Normal)
        {
            // Step 2: Now teardown agents — safe after endpoints drained and ownership released
            await teardownAgentsAsync();

            // GH-7094. Last, so a step the drain interrupted has had the time to end. A bounded wait, and none at all
            // when every report was delivered
            if (Actors != null) await Actors.DrainProgressReportsAsync();

            // What was sent since the first time, in what is left of the same DrainTimeout. Nothing is sent after this
            await drainSendersAsync(timeForSenders, cancellationToken);
            _endpoints.WarnAboutUnsentMessages();
        }

        DurabilitySettings.Cancel();

        // ReSharper disable once SuspiciousTypeConversion.Global
        if (Observer is IAsyncDisposable d)
        {
            await d.DisposeAsync();
        }
    }

    // Answers the time that is left
    private async Task<TimeSpan> drainSendersAsync(TimeSpan time, CancellationToken cancellationToken)
    {
        var isUnlimited = time == Timeout.InfiniteTimeSpan;
        if (time <= TimeSpan.Zero && !isUnlimited) return TimeSpan.Zero;

        var started = Stopwatch.GetTimestamp();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(time);

        await _endpoints.DrainSendersAsync(timeout.Token);

        return isUnlimited ? time : time - Stopwatch.GetElapsedTime(started);
    }

    // GH-7021. Only a Balanced node that drains is seen by peers that could eject it. A quick stop is a crash stand-in
    private void keepHeartbeatWhileStopping()
    {
        if (StopMode != StopMode.Normal || Options.Durability.Mode != DurabilityMode.Balanced) return;
        NodeController?.KeepHeartbeatWhileStopping();
    }

    private async Task stopHeartbeatWhileStoppingAsync()
    {
        try
        {
            if (NodeController is { } controller) await controller.StopHeartbeatWhileStoppingAsync();
        }
        catch (Exception e)
        {
            Logger.LogDebug(e, "Error stopping the heartbeat of a stopping node");
        }
    }

    /// <summary>
    /// GH-6435. A drain that timed out holds the rows of the handlers it could not wait out (GH-4797), but shutdown then
    /// released everything this node owns -- here, and again when the node record is deleted -- while those handlers
    /// were still running, so another node could claim and run the same message before this process exited. Each
    /// receiver still running something moves those rows out of the way of both releases first. A shutdown with nothing
    /// still running moves nothing, and releases everything exactly as before.
    /// </summary>
    private async Task holdRowsStillRunningPastShutdownAsync()
    {
        foreach (var receiver in DurableReceiverRegistry.ReceiversOf(this))
        {
            try
            {
                await receiver.HoldRowsStillRunningPastShutdownAsync();
            }
            catch (Exception e)
            {
                Logger.LogError(e, "Error holding the inbox rows still running at {Uri} past shutdown", receiver.Uri);
            }
        }
    }

    private async Task loadAgentRestrictionsAsync()
    {
        if (Storage is NullMessageStore) return;
        var state = await Storage.Nodes.LoadNodeAgentStateAsync(Cancellation);

        // The pattern grammar of this node's own agent families, on top of the built-in version pattern
        Restrictions = NodeController?.UseFamilyPatterns(state.Restrictions) ?? state.Restrictions;
    }

    /// <summary>
    ///     GH-5046. Only under <see cref="DurabilityMode.ServerlessWithOutbox" />. Puts the inbox for the durability
    ///     pass at the durable local queue's address, replacing a durable local queue that something built there
    ///     before the local transport was removed (GH-5052), and drops every router built before it
    /// </summary>
    private async Task startDurabilityPassInboxAsync(LocalTransport? localTransport, bool routesHandledMessageTypes)
    {
        // GH-5052. A router built during resource setup, before the local transport was removed, builds a durable
        // local queue that would otherwise stay in the active sending agents
        foreach (var stale in Endpoints.ActiveSendingAgents().OfType<DurableLocalQueue>().ToArray())
        {
            await _endpoints.RemoveSendingAgentAsync(stale.Destination);
            stale.SafeDispose();
        }

        var inbox = new DurabilityPassInbox(this, localTransport, routesHandledMessageTypes);
        _endpoints.StoreSendingAgent(inbox);

        PassInbox = inbox;

        // Anything routed before this point was routed without it
        clearAllRouting();
    }

    private void startInMemoryScheduledJobs()
    {
        ScheduledJobs =
            new InMemoryScheduledJobProcessor((ILocalQueue)Endpoints.AgentForLocalQueue(TransportConstants.Replies), Logger)
            {
                Clock = DurabilitySettings.Clock,
                Index = InMemoryScheduled
            };

        // Bit of a hack, but it's necessary. Came up in compliance tests
        if (Storage is NullMessageStore p)
        {
            p.ScheduledJobs = ScheduledJobs;

            // GH-6187. Without a message store, scheduled messages live in memory, and that is what the store's
            // scheduled message management works on
            p.InMemory = InMemoryScheduled;
        }
    }

    private readonly List<ITransport> _transportsFailedBeforeRegistration = new();

    /// <summary>
    /// GH-6927. A Balanced node's row names its control endpoint, and the leader may send that endpoint a StartAgent as
    /// soon as it sees the row. A broker control queue (Rabbit MQ, Azure Service Bus, Amazon SQS) used to be created
    /// only when the transports started, after the row was written, and a broker drops or refuses a message for a
    /// queue that does not exist yet. So connect that one transport and create its control endpoint first. Nothing
    /// listens to it until the transports start, and a message sent to it meanwhile waits in the queue. The database
    /// control queues need none of this: their table exists once storage is migrated, before registration
    /// </summary>
    private async Task provisionNodeControlEndpointAsync()
    {
        if (NodeController == null || Options.ExternalTransportsAreStubbed) return;

        var controlEndpoint = Options.Transports.NodeControlEndpoint;
        if (controlEndpoint == null) return;

        if (Options.Transports.ForScheme(controlEndpoint.Uri.Scheme) is not IProvisionNodeControlEndpoint transport) return;

        try
        {
            await transport.ProvisionNodeControlEndpointAsync(this, controlEndpoint).ConfigureAwait(false);
        }
        catch (Exception e) when (Options.ResourceMigrationFailureMode == ResourceMigrationFailureMode.ContinueOnFailures)
        {
            // The same as a transport that fails in startMessagingTransportsAsync: skipped, and startup goes on
            _transportsFailedBeforeRegistration.Add((ITransport)transport);
            Logger.LogError(e,
                "Failed to create the node control endpoint {Uri} on startup. Continuing startup anyway because ResourceMigrationFailureMode is ContinueOnFailures.",
                controlEndpoint.Uri);
        }
    }

    private async Task startMessagingTransportsAsync()
    {
        // Start up metrics collection
        if (Options.Metrics.Mode != WolverineMetricsMode.SystemDiagnosticsMeter)
        {
            _accumulator.Value.Start();
        }
        
        discoverListenersFromConventions();

        // Pre-compute message type names for global partitioning interceptor
        // This handles MessagesImplementing<T>(), namespace, and assembly scopes
        // that can't be resolved from a string alone
        if (Options.MessagePartitioning.GlobalPartitionedTopologies.Count > 0)
        {
            var knownMessageTypes = Handlers.Groups.Select(x => x.MessageType).ToList();
            foreach (var topology in Options.MessagePartitioning.GlobalPartitionedTopologies)
            {
                topology.ResolveMessageTypeNames(knownMessageTypes);
            }
        }

        Options.MessagePartitioning.AssertTopologyGroupingIsUnambiguous(Handlers.Groups.Select(x => x.MessageType));

        // Build message-type-to-ancillary-store mapping for durable inbox routing.
        // When a handler targets an ancillary store on a different database, incoming
        // envelopes should be persisted in that store for transactional atomicity.
        //
        // AllChains() is every chain, one per (message type, handler type), so a
        // [MartenStore]-attributed handler beside another handler of the same message
        // still makes it into the map. See https://github.com/JasperFx/wolverine/issues/2576.
        if (Stores != null && Stores.HasAnyAncillaryStores())
        {
            var markerTypes = Stores.AncillaryMarkerTypes().ToArray();

            foreach (var chain in Handlers.AllChains())
            {
                var storeType = chain.AncillaryStoreType ?? inferAncillaryStoreType(chain, markerTypes);
                var messageTypeName = chain.MessageType.ToMessageTypeName();

                // A sticky chain speaks only for its own endpoints. Record it per endpoint as well,
                // because one message type handled by several sticky handlers targeting different
                // stores collapses onto a single key in the message type keyed map below, where the
                // last chain registered silently wins for every endpoint. Registered even when
                // storeType is null so that a sticky chain on the main store is not handed a sibling
                // endpoint's ancillary store by the fallback. See GH-3886.
                foreach (var endpoint in chain.Endpoints)
                {
                    Stores.MapEndpointMessageTypeToAncillaryStore(endpoint.Uri, messageTypeName, storeType);
                }

                if (storeType == null) continue;

                Stores.MapMessageTypeToAncillaryStore(messageTypeName, storeType);
            }
        }

        // No local queues if running in Serverless
        if (Options.Durability.Mode is DurabilityMode.Serverless or DurabilityMode.ServerlessWithOutbox)
        {
            Options.Transports.RemoveLocal();
        }

        var failedTransports = new List<ITransport>();
        foreach (var transport in Options.Transports)
        {
            // GH-6927. Already failed, and been logged, while creating the node control endpoint ahead of registration
            if (_transportsFailedBeforeRegistration.Contains(transport))
            {
                failedTransports.Add(transport);
                continue;
            }

            if (!Options.ExternalTransportsAreStubbed)
            {
                try
                {
                    await transport.InitializeAsync(this).ConfigureAwait(false);
                }
                catch (Exception e) when (Options.ResourceMigrationFailureMode == ResourceMigrationFailureMode.ContinueOnFailures)
                {
                    // e.g. a transient broker-provisioning failure during a rolling deploy. Log, skip this
                    // transport's endpoint startup below, and keep the application starting. See GH-3130.
                    failedTransports.Add(transport);
                    Logger.LogError(e,
                        "Failed to initialize Wolverine transport {Transport} on startup. Continuing startup anyway because ResourceMigrationFailureMode is ContinueOnFailures.",
                        transport);
                }
            }
            else
            {
                Logger.LogInformation("'Stubbing' out all external Wolverine transports for testing");
            }
        }

        // GH-3712. Say out loud when a listening endpoint's mode ignores the settings it was given --
        // most importantly Inline together with PartitionProcessingByGroupId(), which silently dropped
        // the group id ordering guarantee. Runs even when the external transports are stubbed, so a
        // test host surfaces the same misconfiguration a deployed one would.
        //
        // Deliberately ahead of the sending agents below: an Inline local queue cannot build one at all,
        // and LocalQueue.BuildAgent()'s throw is a much worse error message than the validator's. See GH-4022.
        // GH-5821. Two endpoints whose names differ only in case share one Uri, and so one identity everywhere Wolverine
        // keys on it. Refuse before any sending agent or listener starts, and whether or not the transports are stubbed.
        // Deliberately after InitializeAsync() rather than before it: some transports' Endpoints() fills in endpoints as
        // a side effect (SQS adds the dead letter queue each listener names), and before initialization a listener's
        // delayed configuration has not yet replaced the default dead letter queue name.
        EndpointNameCollisions.AssertNone(Options.Transports);

        validateListenerConfiguration();

        // GH-5695. After the listeners are compiled, because whether a slot runs every handler type of a message itself
        // depends on its final mode, which endpoint policies and delayed configuration settle in Endpoint.Compile()
        Handlers.AssertPartitionedMessagesHaveOneHandlerType(Options.MessagePartitioning);

        foreach (var transport in Options.Transports)
        {
            // A transport that failed to initialize under ContinueOnFailures has no usable endpoints
            if (failedTransports.Contains(transport)) continue;

            var replyUri = transport.ReplyEndpoint()?.Uri;

            foreach (var endpoint in transport.Endpoints().Where(x => x.AutoStartSendingAgent()))
            {
                // There are a couple other places where senders might be getting
                // started before this point, so latch to avoid double creations
                if (_endpoints.HasSender(endpoint.Uri)) continue;

                var agent = endpoint.StartSending(this, replyUri);
                _endpoints.StoreSendingAgent(agent);
            }
        }

        if (!Options.ExternalTransportsAreStubbed)
        {
            await Endpoints.StartListenersAsync();
        }
        else
        {
            Logger.LogInformation("All external endpoint listeners are disabled because of configuration");
        }
    }

    /// <summary>
    /// GH-3712. Compile every listening endpoint and check its settings against its mode. Compilation has to
    /// happen first, because endpoint policies and delayed configuration are what settle the final mode --
    /// and it is idempotent, so the later StartListenerAsync() call is unaffected.
    /// </summary>
    private void validateListenerConfiguration()
    {
        var listeners = Options.Transports
            .SelectMany(x => x.Endpoints())
            .Where(x => x.IsListener || x is LocalQueue)
            .ToArray();

        foreach (var endpoint in listeners)
        {
            endpoint.Compile(this);
        }

        // GH-4060. Requeue policies are configured on the handler graph -- globally and per chain -- rather than on
        // an endpoint, so the endpoint-scoped rules cannot see them. Handlers.Compile() has already run by this
        // point, so both levels are settled and this is a straight read.
        // GH-5133: through every chain, so a requeue policy on a Separated handler's own chain counts too.
        var requeuePoliciesConfigured = Handlers.AnyRequeuePolicies();

        // A durable broker listener needs somewhere to put its messages. Ancillary stores count: an endpoint can be
        // mapped to one even when the main store is NullMessageStore. The exact type, not "is": a test double that
        // derives from NullMessageStore to stand in for a store is one
        var hasMessageStore = Storage.GetType() != typeof(NullMessageStore) || Stores.HasAnyAncillaryStores();

        ListenerConfigurationValidator.AssertValid(listeners, Logger, requeuePoliciesConfigured,
            Handlers.AnyPausePolicies(), hasMessageStore, Options.BatchDefinitions.Count > 0);

        // GH-5139. Needs the compiled endpoints above, because endpoint policies are what settle the durable mode.
        // A warning rather than a startup failure: the envelope ids only collide when the BROKER copies one message
        // into several of these queues, which Wolverine cannot see from here
        if (Storage is not NullMessageStore)
        {
            var message = DurableFanOutWithoutMessageIdentity(Handlers.Groups, Options.Durability.MessageIdentity);
            if (message != null) Logger.LogWarning(message);
        }
    }

    /// <summary>
    /// GH-5139. Wolverine 7 gives every handler type of a message type its own handler chain, and conventional
    /// or sticky routing binds each chain to a listening endpoint of its own. When a broker copies ONE envelope
    /// into two of those queues -- a topic with two subscriptions, an exchange bound to two queues, an upstream
    /// publisher -- both copies carry the same envelope id. <see cref="MessageIdentity.IdAndDestination"/>, the
    /// explicit opt-in, tells them apart. Under <see cref="MessageIdentity.IdOnly"/>, the default, the second
    /// durable inbox insert is a duplicate, and that handler type never runs the message. Returns the startup warning for that configuration, or null.
    /// </summary>
    /// <remarks>
    /// Local queues are exempt: a local route always sends a new envelope with an id of its own. So is a
    /// message type with only one durable external listener, where there is nothing to collide with.
    /// </remarks>
    internal static string? DurableFanOutWithoutMessageIdentity(IEnumerable<MessageHandlerGroup> groups,
        MessageIdentity identity)
    {
        if (identity == MessageIdentity.IdAndDestination) return null;

        var lines = new List<string>();
        foreach (var group in groups)
        {
            var bound = group.Chains
                .Select(chain => (chain, endpoints: chain.Endpoints
                    .Where(e => e.IsListener && e is not LocalQueue && e.Mode == EndpointMode.Durable)
                    .ToArray()))
                .Where(x => x.endpoints.Length > 0)
                .ToArray();

            if (bound.Length < 2) continue;

            lines.Add($"{Environment.NewLine}  {group.MessageType.FullNameInCode()}: " + bound
                .Select(x => $"{MessageHandlerGroup.HandlerTypeOf(x.chain).FullNameInCode()} ({x.endpoints.Select(e => e.Uri.ToString()).Join(", ")})")
                .Join(", "));
        }

        if (lines.Count == 0) return null;

        return "Wolverine gives each handler type of a message type its own handler chain, and these message types have " +
               "handler chains bound to more than one durable listening endpoint of an external transport. When the broker " +
               "delivers one message to several of those queues, every copy has the same envelope id, and with " +
               "DurabilitySettings.MessageIdentity = MessageIdentity.IdOnly (the default) " +
               "the durable inbox rejects all but the first as a duplicate, so the other handler types never run it. If your " +
               "broker can deliver one message to more than one of these endpoints, " +
               "use opts.Durability.MessageIdentity = MessageIdentity.IdAndDestination, which " +
               "makes the inbox identity the envelope id and the receiving endpoint (and changes the inbox table's " +
               "primary key), or make those endpoints non-durable. Message types:" + string.Concat(lines);
    }

    /// <summary>
    /// Associate a handler chain with an ancillary store it never names with an attribute. A handler
    /// that takes an enrolled EF Core DbContext as a dependency targets that store's database just as
    /// surely as one marked with [Storage], but carries nothing for StorageAttributeEagerPolicy to
    /// find -- so its inbox envelope landed in the main store while the handler committed to the
    /// ancillary one, leaving the envelope permanently Incoming and outside the handler's
    /// transaction. See https://github.com/JasperFx/wolverine/issues/3870.
    ///
    /// The chain's own persistence provider is the only thing that can say who owns its transaction,
    /// so it gets the deciding vote through IPersistenceFrameProvider.TryDetermineTransactionOwnerType.
    /// EF Core answers with the DbContext its transactional middleware picked, so the inbox row lands
    /// in the same database as the SaveChanges. Every other provider answers null, because their
    /// ancillary stores are named with [Storage]/[MartenStore]/[PolecatStore] -- which has already
    /// populated AncillaryStoreType above -- and merely depending on a store interface says nothing
    /// about who commits. Inferring from the dependency graph alone dragged the inbox, and with it
    /// dead-lettering, away from a Marten handler that used an ancillary store purely for read-only
    /// reference queries. See https://github.com/JasperFx/wolverine/issues/3953.
    /// </summary>
    private Type? inferAncillaryStoreType(HandlerChain chain, Type[] markerTypes)
    {
        if (markerTypes.Length == 0) return null;

        try
        {
            // Cheap pre-filter: no marker anywhere in the dependency graph means there is nothing to infer,
            // and the provider (which may build DbContexts to answer) never has to be consulted. A load
            // attribute or a query plan returned from a step reaches its store without appearing in that graph.
            var dependencies = chain.ServiceDependencies(_container, Type.EmptyTypes).ToArray();
            if (!markerTypes.Any(dependencies.Contains) && !Options.CodeGeneration.OrderedPersistenceProviders()
                    .Any(x => chain.DeclarativelyLoadedEntityTypes(x, _container).Any()))
            {
                return null;
            }

            var owner = Options.CodeGeneration.GetPersistenceProviders(chain, _container)
                .TryDetermineTransactionOwnerType(chain, _container);

            return owner != null && markerTypes.Contains(owner) ? owner : null;
        }
        catch (Exception e)
        {
            // Inbox routing must never take the application down at startup. Whatever a provider cannot
            // answer here it will answer -- or fail loudly and specifically about -- at codegen time.
            Logger.LogDebug(e,
                "Unable to determine the transaction owner of {Chain} while mapping handlers to ancillary message stores. Its inbox will use the main store.",
                chain.Description);

            return null;
        }
    }

    private async Task executeIdleSendingAgentCleanup()
    {
        while (!Cancellation.IsCancellationRequested)
        {
            await Task.Delay(Options.Durability.SendingAgentIdleTimeout, Cancellation);
            try
            {
                var idleTimeout = Options.Durability.SendingAgentIdleTimeout;
                // wall clock: compared with LastMessageSentAt, the sending agents' real I/O liveness stamp
                var cutoff = DateTimeOffset.UtcNow.Subtract(idleTimeout);

                foreach (var agent in _endpoints.ActiveSendingAgents().ToArray())
                {
                    if (agent.Endpoint is LocalQueue) continue;
                    if (agent.Endpoint.AutoStartSendingAgent()) continue;

                    // GH-1908 was aimed at ephemeral control and reply queues, and those are never
                    // durable. A durable endpoint's sending agent owns the outbox drain for its
                    // destination, so reaping it strands every envelope staged for that destination
                    // until something rebuilds the agent -- and an endpoint reached only through
                    // EndpointFor(uri) has no subscriptions, so nothing here recognized it as
                    // load bearing. See https://github.com/JasperFx/wolverine/issues/3955.
                    if (agent.Endpoint.Mode == EndpointMode.Durable) continue;

                    if (agent.LastMessageSentAt > cutoff) continue;

                    // GH-7150. One that can't send looks idle too, and nothing else has a copy of what it holds
                    if (agent is IDrainsAtShutdown { HoldsMessages: true }) continue;

                    // It can still hold replies that have waited too long
                    (agent as IDrainsAtShutdown)?.WarnAboutUnsentMessages();

                    Logger.LogInformation("Removing idle sending agent for {Destination}", agent.Destination);
                    await _endpoints.RemoveSendingAgentAsync(agent.Destination);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception e)
            {
                Logger.LogError(e, "Error cleaning up idle sending agents");
            }
        }
    }

    /// <summary>
    /// GH-3973. A batched element type that ALSO has unbatched handlers has two independent execution
    /// paths writing the same entity: the assembled batch on its own local queue, and the unbatched
    /// siblings on the listener receiver's own execution block. A partitioned topology resolves that —
    /// <see cref="resolveBatchExecutionTopologies" /> points the batch at the same slots, so every writer
    /// for one group id is genuinely a single writer. Without one, nothing sequences them.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///         <c>Sequential()</c> on the batch queue does not close this: it serializes the batch against
    ///         itself and against nothing else.
    ///     </para>
    ///     <para>
    ///         The asymmetry is what makes this worth a startup message rather than documentation. With a
    ///         <c>GlobalPartitioned</c> topology the configuration is safe; without one — embedded hosts,
    ///         single-node deployments, most test fixtures — the same code has two concurrent writers to one
    ///         event stream, and it surfaces as intermittent stream-version collisions under load. A defect
    ///         is therefore unreachable in the configuration the tests use and reachable in the one that
    ///         ships.
    ///     </para>
    /// </remarks>
    private void warnOrAssertUnsequencedBatchExecution()
    {
        if (Options.BatchDefinitions.Count == 0)
        {
            return;
        }

        // GH-5138. Only a group with both handler chains and a batch has a second writer: an element type with no
        // unbatched handler has no group, or a group with no batch
        foreach (var directGroup in Handlers.Groups)
        {
            if (directGroup.Batch is not { } batch || directGroup.Chains.Count == 0)
            {
                continue;
            }

            // Sequenced onto a shared partitioned topology by GH-3867 -- single writer per group id.
            if (batch.ExecutionSlots is { Count: > 0 })
            {
                continue;
            }

            var elementType = batch.ElementType.NameInCode();
            var directHandlers = directGroup.Chains.SelectMany(x => x.Handlers)
                .Select(x => $"{x.HandlerType.NameInCode()}.{x.Method.Name}()").Join(", ");

            var message =
                $"Unsequenced batch execution for message type '{batch.ElementType.FullNameInCode()}': it has BOTH unbatched handlers ({directHandlers}) " +
                $"and a BatchMessagesOf<{elementType}>() batch handler ({elementType}[]), and Wolverine could not sequence them against each other. " +
                $"The assembled batch executes on local queue '{batch.LocalExecutionQueueName}' while the unbatched handlers execute on the listener's own " +
                $"execution block, so both may write the same entity concurrently -- which typically surfaces as intermittent concurrency or stream-version " +
                $"collisions under load rather than as an obvious failure. " +
                $"To sequence them, put '{elementType}' into a GlobalPartitioned message topology, which lets Wolverine choose the batch's execution slot from " +
                $"the batch's group id. Note Sequential() on the batch queue does NOT close this: it serializes the batch against itself only. " +
                $"(Call opts.AssertBatchExecutionIsSequenced() to make Wolverine throw on this instead of warning.)";

            if (Options.AssertsBatchExecutionIsSequenced)
            {
                throw new InvalidOperationException(message);
            }

            Logger.LogWarning(message);
        }
    }

    /// <summary>
    /// GH-3867. When a batched element type already belongs to a partitioned message topology, the
    /// unbatched handlers for a given group id are being sequenced onto one topology slot while the
    /// assembled batch goes to its own dedicated local queue — a different execution block, so the
    /// batch races the very handlers the topology just sequenced. Point the batch at the same
    /// topology so its slot is chosen from the batch's group id.
    /// </summary>
    private void resolveBatchExecutionTopologies()
    {
        if (Options.BatchDefinitions.Count == 0)
        {
            return;
        }

        foreach (var batch in Options.BatchDefinitions)
        {
            // GH-5200. 7.0 groups the batches of any element type in a partitioned topology by group id, wherever
            // they execute. Without it a batch envelope has no group id and draws a random slot downstream, so the
            // batch silently gives up the ordering its unbatched siblings keep. Non-partitioned batching is left
            // alone, and so is a batcher the application supplied.
            if (!Options.V6DefaultsRestored && !batch.GroupByGroupIdOptedOut && batch.UsesDefaultBatcher &&
                belongsToPartitionedTopology(batch.ElementType))
            {
                batch.GroupByGroupId();
            }

            // Naming a queue, or asking for a dedicated one outright, is an explicit choice to run
            // the batches somewhere of your own choosing. Respect it.
            if (batch.IsLocalQueueExplicit || batch.ForcesDedicatedQueue)
            {
                continue;
            }

            var slots = findPartitionedExecutionSlots(batch.ElementType);
            if (slots == null)
            {
                continue;
            }

            batch.ExecutionSlots = slots;

            foreach (var slot in slots)
            {
                // These queues now receive the batches produced by the very messages they execute,
                // which closes a cycle through the batching channel's bounded buffers. Same
                // reasoning as GH-3287's unbounded local queues; see Endpoint.HostsBatchExecution.
                slot.HostsBatchExecution = true;
            }

            // Slotting a batch requires the batch to belong to exactly one group, which the default
            // tenant-only batcher cannot promise. Swap it for the group-id batcher — but leave a
            // batcher the application supplied alone, since it may stamp group ids itself.
            if (batch.UsesDefaultBatcher)
            {
                batch.GroupByGroupId();
            }
        }
    }

    private bool belongsToPartitionedTopology(Type elementType)
    {
        var partitioning = Options.MessagePartitioning;
        return partitioning.TryFindGlobalTopology(elementType, out _) || partitioning.TryFindTopology(elementType, out _);
    }

    /// <summary>
    /// The local queues an element type's partitioned topology executes on, or null when it does not
    /// belong to one. A global topology's companion local queues win over a purely local sharded
    /// topology because global partitioning is the stronger guarantee of the two.
    /// </summary>
    private IReadOnlyList<Endpoint>? findPartitionedExecutionSlots(Type elementType)
    {
        var partitioning = Options.MessagePartitioning;

        if (partitioning.TryFindGlobalTopology(elementType, out var global) && global!.LocalTopology != null)
        {
            return global.LocalTopology.Slots;
        }

        if (partitioning.TryFindTopology(elementType, out var topology) &&
            topology is Partitioning.LocalPartitionedMessageTopology local)
        {
            return local.Slots;
        }

        // A sharded topology over an EXTERNAL transport has no local queue to enqueue a batch onto —
        // its unbatched handlers execute inside the listener's own sharded block. Nothing to target.
        return null;
    }

    private void applyBatchProbePolicies()
    {
        if (Options.BatchDefinitions.Count == 0)
        {
            return;
        }

        foreach (var batch in Options.BatchDefinitions)
        {
            if (batch.ProbeIndividuallyAfterAttempts is not { } attempts)
            {
                continue;
            }

            // The failure rule lives on the batch handler chain (the T[] handler), matching any exception:
            // retry the whole batch until it has failed `attempts` times, then re-run each member as its
            // own size-1 batch so only the failing one dead-letters.
            // Includes a batch handler registered with AddMessageHandler, which would otherwise lose this rule
            // without a word: it is not a discovered chain, but it is the chain the batch runs on.
            var batchChain = Handlers.ChainOrRegisteredHandlerChainFor(batch.Batcher.BatchMessageType);
            if (batchChain == null)
            {
                continue;
            }

            batchChain.OnException<Exception>()
                .ContinueWith(new Batching.ProbeIndividuallyContinuationSource(attempts));
        }
    }

    private List<Type> conventionallyRoutedMessageTypes()
    {
        var handledMessageTypes = Handlers.Groups.Select(x => x.MessageType).ToList();

        // Include batch element types so that conventional routing creates listeners for
        // the element type (e.g., BatchedItem) rather than only the array type (BatchedItem[])
        foreach (var batch in Options.BatchDefinitions)
        {
            if (!handledMessageTypes.Contains(batch.ElementType))
            {
                handledMessageTypes.Add(batch.ElementType);
            }
        }

        return handledMessageTypes;
    }

    /// <summary>
    /// GH-6630. <c>describe-event-model</c>, <c>write-specs</c> and <c>scaffold</c> build the host and never start it,
    /// so the listeners (and sender subscriptions) a broker routing convention creates at startup -- RabbitMQ, Azure
    /// Service Bus, Amazon SQS or GCP Pub/Sub <c>UseConventionalRouting()</c> -- never existed there, and the Event
    /// Model had no inbound edge, external system or binding for the messages that arrive through them. This runs the
    /// same discovery the start does, for the conventions known to only create and configure endpoint objects, so the
    /// endpoints exist on the unstarted host as they would on a started one. It opens no broker connection and builds
    /// no sending agent: no transport is initialized and no endpoint is compiled. Nothing on a started host, nor on a
    /// host whose external transports are stubbed or that runs as a mediator only -- the start discovers none there
    /// either. The discovery is idempotent, so a host started after this still discovers each listener once.
    /// Needs the handler graph compiled, as the Event Model itself does.
    /// </summary>
    internal void DiscoverConventionalEndpointsForDescription()
    {
        if (_hasStarted || Options.ExternalTransportsAreStubbed || !Handlers.HasCompiled) return;
        if (Options.Durability.Mode == DurabilityMode.MediatorOnly) return;

        var conventions = Options.RoutingConventions.OfType<IDiscoversEndpointsWithoutTheBroker>().ToArray();
        if (conventions.Length == 0) return;

        var handledMessageTypes = conventionallyRoutedMessageTypes();

        // In the order the start runs them: every convention's listeners, then every convention's senders
        foreach (var convention in conventions)
        {
            convention.DiscoverListeners(this, handledMessageTypes);
        }

        foreach (var convention in conventions)
        {
            convention.PreregisterSenders(handledMessageTypes, this);
        }
    }

    private bool _localQueuesDescribed;

    /// <summary>
    ///     GH-6682. The local queues each handled message type is routed to, assigned on a host that is never started, as
    ///     <c>describe-event-model</c> and <c>scaffold</c> build it, so the Event Model can report the queue a message goes
    ///     through. The same assignment a real start makes, run once; nothing is started. Nothing on a started host, before
    ///     the handler graph has compiled, or in a durability mode without local queues.
    /// </summary>
    internal void DiscoverLocalQueuesForDescription()
    {
        if (_hasStarted || _localQueuesDescribed || !Handlers.HasCompiled) return;
        if (Options.Durability.Mode is not (DurabilityMode.Balanced or DurabilityMode.Solo)) return;

        _localQueuesDescribed = true;
        Options.LocalRouting.DiscoverListeners(this, conventionallyRoutedMessageTypes());
    }

    private void discoverListenersFromConventions()
    {
        // Let any registered routing conventions discover listener endpoints
        var handledMessageTypes = conventionallyRoutedMessageTypes();

        if (!Options.ExternalTransportsAreStubbed)
        {
            foreach (var routingConvention in Options.RoutingConventions)
            {
                routingConvention.DiscoverListeners(this, handledMessageTypes);
            }

            // ALSO pre-register sender subscription metadata for each handled
            // message type so that endpoint policies (e.g.
            // UseDurableOutboxOnAllSendingEndpoints) apply to conventionally-
            // routed sender endpoints. Without this, transports like RabbitMQ
            // create the sender endpoint as a side effect of listener
            // discovery (ApplyListenerRoutingDefaults), but the Subscription
            // metadata used by AllSenders policies is added lazily by
            // DiscoverSenders only on the first publish — by which point
            // BrokerTransport.InitializeAsync has already Compile()'d the
            // endpoint with no subscriptions and Endpoint._hasCompiled
            // short-circuits the policy from ever applying. See GH-2588.
            //
            // PreregisterSenders is intentionally lighter than DiscoverSenders
            // — it does NOT build the sending agent (which would need a live
            // broker connection that hasn't been opened yet). The full
            // DiscoverSenders still runs lazily on first publish via
            // RoutingFor; by then the endpoint has already been compiled with
            // the subscription in place, so the policy decisions stick.
            foreach (var routingConvention in Options.RoutingConventions)
            {
                routingConvention.PreregisterSenders(handledMessageTypes, this);
            }
        }
        else
        {
            Logger.LogInformation("External transports are disabled, skipping conventional listener discovery");
        }

        Options.LocalRouting.DiscoverListeners(this, handledMessageTypes);

        // GH-5137. Every listener is bound to its chains by now
        Handlers.AssertOneChainPerEndpoint();

        // GH-5916. Ahead of GH-5695's check, which counts only the handler types each topology declares
        Options.MessagePartitioning.HandlerScopes.AssertValid(Handlers);

        // GH-5917
        Handlers.AssertGlobalPartitionedBatchesHaveNoOtherHandlers(Options.MessagePartitioning);

        // GH-5920
        Handlers.AssertShardedBatchesHaveNoUnboundHandlers(Options.MessagePartitioning);

        // GH-5695
        warnAboutGlobalPartitionedMessagesWithSeveralHandlerTypes();
    }

    private void warnAboutGlobalPartitionedMessagesWithSeveralHandlerTypes()
    {
        foreach (var (topology, messageType, chains) in
                 Options.MessagePartitioning.HandlerScopes.GlobalTopologiesThatLoseGroupOrdering(Handlers))
        {
            Logger.LogWarning(
                "Message type {MessageType} belongs to the global partitioned topology {Topology} and is handled by " +
                "more than one handler type ({HandlerTypes}). Each handler type runs on its own local queue, so the " +
                "topology's slot relays the message to those queues and moves on, and the messages of one group can " +
                "run concurrently and out of order in each handler type. Per-group ordering is lost. To keep it, " +
                "handle this message type in one handler type, or, when several global topologies publish it, declare " +
                "one handler type on each topology with HandledBy<THandler>() so it runs right on that topology's " +
                "slots. An opt-in that runs every handler type on the slot, in order, is planned for global " +
                "topologies (https://github.com/JasperFx/wolverine/issues/5695)",
                messageType.FullNameInCode(), ((IPartitionedTopology)topology).Name,
                MessageHandlerGroup.Describe(chains));
        }
    }

    /// <summary>
    ///     GH-5671. The background check started by <see cref="DurabilitySettings.WarnAboutUnknownStoredMessageTypes" />,
    ///     or null when it is off
    /// </summary>
    internal Task? UnknownStoredMessageTypeCheck { get; private set; }

    private async Task warnAboutUnknownStoredMessageTypesAsync()
    {
        try
        {
            var report = await UnknownStoredMessageTypes.FindAsync(this, token: Cancellation).ConfigureAwait(false);

            if (report.HasUnknownTypes)
            {
                Logger.LogWarning("{UnknownStoredMessageTypes}", report.ToWarningMessage());
            }

            foreach (var failure in report.Failures)
            {
                Logger.LogWarning(
                    "Could not check message store '{StoreName}' ({StoreUri}) for stored messages whose message type name no handler or alias recognises: {Reason}",
                    failure.StoreName, failure.StoreUri, failure.Reason);
            }

            foreach (var uri in report.UncheckedStores)
            {
                Logger.LogInformation(
                    "Message store {StoreUri} cannot count its stored messages by message type, so it was not checked for unknown message types",
                    uri);
            }
        }
        catch (OperationCanceledException) when (Cancellation.IsCancellationRequested)
        {
            // Shutting down
        }
        catch (Exception e)
        {
            Logger.LogWarning(e, "The check for stored messages whose message type name no handler or alias recognises failed");
        }
    }

    private readonly List<Action<JsonTypeInfoAssertion>> _jsonTypeInfoSources = new();
    private bool _jsonTypeInfoAsserted;

    /// <summary>
    ///     GH-6566. Add the JSON types a chain collection mapped outside of Wolverine reads and writes, Wolverine.Http's
    ///     endpoints, to the startup check of <see cref="WolverineOptions.AssertAllJsonTypeInfoExists" />. Checked on
    ///     its own, right away, if Wolverine has already started.
    /// </summary>
    internal void AddJsonTypeInfoRequirements(Action<JsonTypeInfoAssertion> source)
    {
        lock (_jsonTypeInfoSources)
        {
            if (!_jsonTypeInfoAsserted)
            {
                _jsonTypeInfoSources.Add(source);
                return;
            }
        }

        if (!JsonTypeInfoAssertion.Applies(Options)) return;

        var assertion = new JsonTypeInfoAssertion();
        source(assertion);
        assertion.AssertAll();
    }

    private void assertJsonTypeInfo(bool routesArePrepopulated)
    {
        Action<JsonTypeInfoAssertion>[] sources;
        lock (_jsonTypeInfoSources)
        {
            _jsonTypeInfoAsserted = true;
            sources = _jsonTypeInfoSources.ToArray();
        }

        if (Options.LightweightMode || !JsonTypeInfoAssertion.Applies(Options)) return;

        var assertion = new JsonTypeInfoAssertion();
        if (routesArePrepopulated)
        {
            addMessageJsonTypeRequirements(assertion);
        }

        foreach (var source in sources) source(assertion);

        try
        {
            assertion.AssertAll();
        }
        catch (Exception)
        {
            // A start that failed here must fail the same way if it is attempted again
            lock (_jsonTypeInfoSources)
            {
                _jsonTypeInfoAsserted = false;
            }

            throw;
        }
    }

    /// <summary>
    ///     GH-6566. The message types that cross a <see cref="SystemTextJsonSerializer" />: every route that serializes,
    ///     which is any route but one to a local queue that is not durable, and every handled message type when one of
    ///     the application's own external listeners deserializes with one. Wolverine's own message types and endpoints
    ///     (reply and control queues), and <c>ISerializable</c> message types, which carry their own serializer, are not
    ///     checked.
    /// </summary>
    private void addMessageJsonTypeRequirements(JsonTypeInfoAssertion assertion)
    {
        static bool isCandidate(Type type) =>
            !type.IsInterface && !type.IsAbstract && !type.IsGenericTypeDefinition &&
            !type.CanBeCastTo(typeof(ISerializable)) && type.Assembly != typeof(WolverineOptions).Assembly;

        foreach (var messageType in Handlers.AllMessageTypes().Distinct().Where(isCandidate))
        {
            foreach (var route in RoutingFor(messageType).Routes.OfType<Routing.MessageRoute>())
            {
                if (route.Serializer is not SystemTextJsonSerializer json) continue;
                if (route.Endpoint is LocalQueue { Mode: not EndpointMode.Durable }) continue;

                assertion.Require(json.Options, "Wolverine's System.Text.Json message serializer", messageType,
                    $"sent to {route.Uri}");
            }
        }

        var listeners = Options.Transports.AllEndpoints()
            .Where(x => x.IsListener && x is not (LocalQueue or Transports.Stub.StubEndpoint) &&
                        x.Role == EndpointRole.Application && !x.IsUsedForReplies)
            .Select(x => (x.Uri, Json: (x.DefaultSerializer ?? Options.DefaultSerializer) as SystemTextJsonSerializer))
            .Where(x => x.Json != null)
            .ToArray();

        if (listeners.Length == 0) return;

        foreach (var messageType in Handlers.Chains.Select(x => x.MessageType).Distinct().Where(isCandidate))
        {
            foreach (var listener in listeners)
            {
                assertion.Require(listener.Json!.Options, "Wolverine's System.Text.Json message serializer", messageType,
                    $"handled, and received at {listener.Uri}");
            }
        }
    }

    private readonly List<Action> _preBuiltTypeChecks = new();
    private bool _preBuiltTypeChecksHaveRun;

    /// <summary>
    ///     GH-6419. Run <paramref name="check" /> when Wolverine starts, next to
    ///     <see cref="HandlerGraph.AssertPreBuiltTypesExist" />, or right away if Wolverine has already got that far.
    ///     For a chain collection that is mapped in <c>Program.cs</c>, such as Wolverine.Http's endpoints: mapping
    ///     happens before <c>RunJasperFxCommands</c> hands over to the command, so a check made while mapping cannot
    ///     know whether the command needs the generated code at all (<c>help</c>, <c>describe-routing</c>,
    ///     <c>openapi</c> and the rest do not). By the time Wolverine starts, a command that does not need it has
    ///     already said so with <see cref="DynamicCodeBuilder.WithinCodegenCommand" />, and a command that never
    ///     starts the host never gets here.
    /// </summary>
    internal void AssertPreBuiltTypesOnStartup(Action check)
    {
        lock (_preBuiltTypeChecks)
        {
            if (!_preBuiltTypeChecksHaveRun)
            {
                _preBuiltTypeChecks.Add(check);
                return;
            }
        }

        // Mapped after Wolverine started, as an application composing its endpoints in a Startup.Configure()
        // that runs after Wolverine's own hosted service can. Nothing will call this later, so check now.
        check();
    }

    /// <summary>
    ///     GH-6483. Run <paramref name="action" /> when Wolverine starts, once the message handlers are compiled, or right
    ///     away if Wolverine has already got that far. Shares the timing of <see cref="AssertPreBuiltTypesOnStartup" />,
    ///     so it never runs for a command that does not start the host. An exception from it fails the start.
    /// </summary>
    internal void RunOnStartupAfterHandlersAreCompiled(Action action) => AssertPreBuiltTypesOnStartup(action);

    private readonly List<Action> _routingChecks = new();
    private bool _routingChecksHaveRun;

    /// <summary>
    ///     GH-6575. Run <paramref name="check" /> when Wolverine starts, once the messaging transports have started and the
    ///     message routing is known, or right away if Wolverine has already got that far. An exception from it fails the
    ///     start. Never runs for a command that does not start the host.
    /// </summary>
    internal void RunOnStartupAfterRoutingIsKnown(Action check)
    {
        lock (_routingChecks)
        {
            if (!_routingChecksHaveRun)
            {
                _routingChecks.Add(check);
                return;
            }
        }

        check();
    }

    private void runChecksAfterRoutingIsKnown()
    {
        Action[] checks;
        lock (_routingChecks)
        {
            _routingChecksHaveRun = true;
            checks = _routingChecks.ToArray();
        }

        try
        {
            foreach (var check in checks) check();
        }
        catch (Exception)
        {
            lock (_routingChecks)
            {
                _routingChecksHaveRun = false;
            }

            throw;
        }
    }

    private void runPreBuiltTypeChecks()
    {
        Action[] checks;
        lock (_preBuiltTypeChecks)
        {
            _preBuiltTypeChecksHaveRun = true;
            checks = _preBuiltTypeChecks.ToArray();
        }

        try
        {
            foreach (var check in checks) check();
        }
        catch (Exception)
        {
            // A start that failed here must fail the same way if it is attempted again, not find the checks spent
            lock (_preBuiltTypeChecks)
            {
                _preBuiltTypeChecksHaveRun = false;
            }

            throw;
        }
    }

    internal Task StartLightweightAsync()
    {
        if (_hasStarted)
        {
            return Task.CompletedTask;
        }

        applyLightweightMode();

        // So that you get valid information in the describe command and other diagnostics
        foreach (var endpoint in Options.Transports.AllEndpoints())
        {
            endpoint.Compile(this);
        }

        return StartAsync(CancellationToken.None);
    }
}

public enum StopMode
{
    Normal,
    
    /// <summary>
    /// Honestly, don't use this except in Wolverine testing...
    /// </summary>
    Quick
}
