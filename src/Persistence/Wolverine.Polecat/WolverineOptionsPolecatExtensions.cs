using System.Diagnostics.CodeAnalysis;
using JasperFx;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.Events.Subscriptions;
using Polecat;
using Microsoft.Extensions.DependencyInjection;
using JasperFx.Events.Documents;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Wolverine.Polecat.Distribution;
using Wolverine.Polecat.Publishing;
using Wolverine.Polecat.Subscriptions;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Agents;
using ManagedDistributionDaemonModeValidator = Wolverine.Persistence.EventSourcing.Distribution.ManagedDistributionDaemonModeValidator;
using Wolverine.SqlServer.Persistence;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;
using MultiTenantedMessageStore = Wolverine.Persistence.Durability.MultiTenantedMessageStore;

namespace Wolverine.Polecat;

internal class MapEventTypeMessages : IWolverineExtension
{
    public void Configure(WolverineOptions options)
    {
        options.MapGenericMessageType(typeof(IEvent<>), typeof(Event<>));
    }
}

// GH-4902. Polecat's integration only reaches the service collection, so the envelope id choice is applied
// through an extension, which Wolverine runs after the UseWolverine() configuration and before startup.
// True forces SQL Server-ordered ids; false pins the default ids so the automatic switch does not apply,
// unless something was chosen explicitly already
internal class PolecatEnvelopeIdChoice(bool optimizeEnvelopeIdsForSqlServer) : IWolverineExtension
{
    public void Configure(WolverineOptions options)
    {
        if (optimizeEnvelopeIdsForSqlServer)
        {
            options.EnvelopeIdGeneration = EnvelopeIdGeneration.NewIdSqlServerOrder;
        }
        else if (!options.EnvelopeIdGenerationIsExplicit)
        {
            options.EnvelopeIdGeneration = EnvelopeIdGeneration.NewId;
        }
    }
}

public static class WolverineOptionsPolecatExtensions
{
    /// <summary>
    ///     Integrate Polecat with Wolverine's persistent outbox and add Polecat-specific middleware
    ///     to Wolverine, optionally opting into envelope ids ordered for SQL Server
    /// </summary>
    /// <param name="optimizeEnvelopeIdsForSqlServer">
    /// GH-4902. Polecat keeps Wolverine's envelopes in SQL Server, so when it is every message store in the
    /// application Wolverine already switches to <see cref="EnvelopeIdGeneration.NewIdSqlServerOrder"/> at
    /// startup, unless <see cref="WolverineOptions.EnvelopeIdGeneration"/> was set explicitly. True sets it
    /// explicitly anyway. False opts out of the automatic switch and keeps the default ids -- use that when this
    /// application sends messages to services that store their envelopes in PostgreSQL. An explicit
    /// EnvelopeIdGeneration is left alone when false, and there is no schema change either way.
    /// </param>
    public static PolecatConfigurationExpression IntegrateWithWolverine(
        this PolecatConfigurationExpression expression,
        bool optimizeEnvelopeIdsForSqlServer,
        Action<PolecatIntegration>? configure = null)
    {
        expression.Services.AddSingleton<IWolverineExtension>(new PolecatEnvelopeIdChoice(optimizeEnvelopeIdsForSqlServer));

        return expression.IntegrateWithWolverine(configure);
    }

    /// <summary>
    ///     Integrate Polecat with Wolverine's persistent outbox and add Polecat-specific middleware
    ///     to Wolverine
    /// </summary>
    // GH-4825. Polecat registers JasperFx's DeadLetterEvent as a document, and its DocumentMapping then
    // finds the identity by walking GetProperties() for an "Id" member. Nothing statically reflects over
    // DeadLetterEvent.Id, so ILC drops the property metadata and a native image fails while the first HTTP
    // chain is built: "Document type 'JasperFx.Events.Daemon.DeadLetterEvent' must have a public property
    // named 'Id'...". Found by Wolverine.AotSmoke.Polecat.
    //
    // Declared here because this is the assembly a Wolverine + Polecat application statically reaches.
    // The registration itself is Polecat's, so a Polecat app published WITHOUT Wolverine hits the same
    // gap and wants the annotation upstream; this does not take that fix's place.
    // Fully qualified deliberately: a `using JasperFx.Events.Daemon` here makes IProjectionCoordinator
    // ambiguous against Wolverine.Polecat.Distribution's own.
    [DynamicDependency(DynamicallyAccessedMemberTypes.All, typeof(JasperFx.Events.Daemon.DeadLetterEvent))]
    public static PolecatConfigurationExpression IntegrateWithWolverine(
        this PolecatConfigurationExpression expression,
        Action<PolecatIntegration>? configure = null)
    {
        var integration = expression.Services.AddCorePolecatWiring(configure);

        expression.Services.AddScoped<IPolecatOutbox, PolecatOutbox>();

        // GH-4145 (the GH-3001 pattern, ported from Wolverine.Marten): structural scope priming for
        // Polecat sessions. When a handler falls back to service location, the generated code primes the
        // child scope's ScopedDocumentSessionHolder with the handler's outbox-enrolled IDocumentSession
        // (PrimeScopedSessionFrame). Decorate Polecat's own IDocumentSession / IQuerySession scoped
        // registrations so service-located resolution prefers that primed session -- enrolled with the
        // active outbox -- instead of a separate, un-enrolled session. Non-handler scopes (the holder is
        // empty) fall back to Polecat's original session factory. (The holder itself is registered by
        // AddCorePolecatWiring, because PolecatIntegration's scoping frame source needs it whether or
        // not this host has a main store.)
        expression.Services.PreferPrimedSession<IDocumentSession>(primedSession);
        expression.Services.PreferPrimedSession<IQuerySession>(primedSession);

        // GH-3956: Polecat registers its own interfaces, never the store-agnostic
        // JasperFx.Events.Documents contracts its session types already implement, so a service depending
        // on one of those could not be resolved at all on a stock host. Handler PARAMETERS are satisfied by
        // codegen (DocumentSessionContractSource, GH-5141); these registrations cover everything codegen does not
        // see -- a service-located contract, or one injected into a class that a handler depends on.
        //
        // Deliberately delegating to IDocumentSession / IQuerySession rather than to a fresh session, so
        // the PreferPrimedSession decoration above applies: inside a handler scope these resolve to the
        // handler's outbox-enrolled session, not a separate un-enrolled one.
        expression.Services.TryAddScoped<IDocumentSessionOperations>(s => s.GetRequiredService<IDocumentSession>());
        expression.Services.TryAddScoped<IDocumentWriteOperations>(s => s.GetRequiredService<IDocumentSession>());
        expression.Services.TryAddScoped<IDocumentReadOperations>(s => s.GetRequiredService<IQuerySession>());

        // IDocumentStore implements both of these, and it is a singleton, so this is a straight alias.
        expression.Services.TryAddSingleton<IDocumentSessionFactory>(s => s.GetRequiredService<IDocumentStore>());
        expression.Services
            .TryAddSingleton<IDocumentSessionFactory<IDocumentSession, IQuerySession>>(s =>
                (IDocumentSessionFactory<IDocumentSession, IQuerySession>)s.GetRequiredService<IDocumentStore>());

        expression.Services.AddSingleton<DatabaseSettings>(s =>
        {
            var store = s.GetRequiredService<IMessageStore>() as IMessageDatabase;
            if (store != null) return store.Settings;

            return new DatabaseSettings();
        });

        expression.Services.AddSingleton<IMessageStore>(s =>
        {
            var store = s.GetRequiredService<IDocumentStore>();
            var runtime = s.GetRequiredService<IWolverineRuntime>();
            var logger = s.GetRequiredService<ILogger<SqlServerMessageStore>>();

            // Mirror Wolverine.Marten: when no message-storage schema is configured, inherit the
            // Polecat store's DatabaseSchemaName so distinct-schema Polecat services are isolated by
            // default (separate durability tables: dead letters, nodes/assignments, …) instead of
            // all sharing the "wolverine" schema. See GH-3175.
            var schemaName = integration.MessageStorageSchemaName ??
                             runtime.Options.Durability.MessageStorageSchemaName ??
                             store.Options.DatabaseSchemaName ??
                             "wolverine";

            // GH-3445: honor Polecat's database-per-tenant on the primary store just like the ancillary
            // path (and the Marten twin at WolverineOptionsMartenExtensions.cs) — build a
            // MultiTenantedMessageStore over a PolecatMessageDatabaseSource so each tenant's envelope
            // storage lands in that tenant's database, with a "main" store for tenant-neutral operations.
            // Dispatch on cardinality rather than the tenancy's type name (see the ancillary seam's note
            // on marten#4864). This is where MainDatabaseConnectionString is finally read.
            if (store.Options.Tenancy != null &&
                store.Options.Tenancy.Cardinality != JasperFx.Descriptors.DatabaseCardinality.Single)
            {
                return BuildMultiTenantedMessageStore(schemaName, store, runtime,
                    integration.MainDatabaseConnectionString);
            }

            return BuildSqlServerMessageStore(schemaName, store, runtime, logger);
        });

        expression.Services.AddSingleton<IConfigurePolecat, PolecatOverrides>();

        expression.Services.AddSingleton<OutboxedSessionFactory>();

        // CritterWatch / saga-explorer diagnostic surface. GH-5142: a Polecat
        // saga is a Polecat document, not a row in Wolverine's lightweight
        // SQL Server saga tables, so this used to register DatabaseSagaStoreDiagnostics
        // over tables Polecat sagas are never written to, and the saga explorer
        // showed nothing. The document-store diagnostics read the documents,
        // with the same implementation Marten uses.
        expression.Services.AddSingleton<Wolverine.Persistence.Sagas.ISagaStoreDiagnostics>(s =>
            new Wolverine.Persistence.Sagas.DocumentStoreSagaStoreDiagnostics(
                s.GetRequiredService<IWolverineRuntime>(),
                s.GetRequiredService<IDocumentStore>(),
                typeof(Wolverine.Polecat.Persistence.Sagas.PolecatPersistenceFrameProvider),
                "Polecat")
            {
                StorageProbe = Wolverine.Polecat.Persistence.Sagas.PolecatSagaStorageProbe.For(
                    s.GetRequiredService<IDocumentStore>()),
                // GH-6513: off for database-per-tenant, so there is no default tenant to count
                HasDefaultTenant = s.GetRequiredService<IDocumentStore>().Options.DefaultTenantUsageEnabled,
                // GH-6540: a named tenant is refused where the store cannot scope to it. GH-6534: conjoined tenants are
                // counted and swept one by one
                ScopesTenants = Wolverine.Polecat.Persistence.Sagas.PolecatSagaTenancy.ScopesTenants(
                    s.GetRequiredService<IDocumentStore>()),
                KnownTenants = Wolverine.Polecat.Persistence.Sagas.PolecatSagaTenancy.KnownTenants(
                    s.GetRequiredService<IDocumentStore>())
            });

        // GH-3365: do NOT bridge the primary store to the store-agnostic JasperFx.Events.IEventStore
        // here. Polecat's own AddPolecat() registers IEventStore for the primary DocumentStore on every
        // overload (verified against the 4.8.0 floor of our package range), exactly the way AddMarten
        // does — which is why Wolverine.Marten registers nothing of the sort for its primary store
        // either. An earlier Polecat did not, so GH-3133 / GH-3219 added a bridge here; once Polecat
        // started registering it, the two stacked and GetServices<IEventStore>() handed back the very
        // same DocumentStore instance twice. Everything enumerating the registered stores then
        // double-counted the primary (e.g. CritterWatch's EventProgressionPoller polling it twice per
        // pass). `bootstrapping_ancillary_polecat_stores_with_wolverine` pins the resulting shape —
        // primary once, each ancillary once — so this fails loudly should Polecat ever drop its own
        // registration.
        //
        // The ancillary bridge in AncillaryWolverineOptionsPolecatExtensions IS still required:
        // AddPolecatStore<T>() does not register IEventStore for the T store.

        if (integration.UseWolverineManagedEventSubscriptionDistribution)
        {
            // GH-5141: the agent family, coordinator and validator are Wolverine core's, shared with Marten
            // and Fisher. Polecat's IProjectionCoordinator resolves the one coordinator instance.
            expression.Services.AddEventSubscriptionAgentFamily();
            expression.Services.AddSingleton<WolverineProjectionCoordinator>();
            expression.Services.AddSingleton<IProjectionCoordinator>(s => s.GetRequiredService<WolverineProjectionCoordinator>());

            // GH-6605: and JasperFx's base interface, the one store-agnostic callers resolve (Bobcat's ResetAsync,
            // CritterWatch). Without it they found no coordinator at all and truncated under running agents.
            expression.Services.AddSingleton<JasperFx.Events.Daemon.IProjectionCoordinator>(s =>
                s.GetRequiredService<WolverineProjectionCoordinator>());

            // GH-5141: refuse a competing Polecat-side daemon (Solo/HotCold) at host start, as Marten does
            // (GH-3388). Polecat had no such check: the combination hung instead of failing.
            ManagedDistributionDaemonModeValidator.Register(expression.Services, s =>
            {
                var mode = ((DocumentStore)s.GetRequiredService<IDocumentStore>()).Options.DaemonSettings.AsyncMode;
                if (mode is JasperFx.Events.Daemon.DaemonMode.Solo or JasperFx.Events.Daemon.DaemonMode.HotCold)
                {
                    return ManagedDistributionDaemonModeValidator.MessageFor("Polecat's async daemon", mode,
                        $"Remove the Polecat-side daemon choice (AddAsyncDaemon(DaemonMode.{mode}))");
                }

                // GH-6605: another coordinator registered over Wolverine's would shadow it
                return ManagedDistributionDaemonModeValidator.ShadowedCoordinatorMessage(s, "Polecat",
                    typeof(IProjectionCoordinator), "a projection coordinator registered after IntegrateWithWolverine()");
            });
        }

        return expression;
    }

    /// <summary>
    ///     The part of the Polecat integration that is a fact about <em>Polecat being in this
    ///     application</em> rather than about the main <c>IDocumentStore</c>: the codegen strategies,
    ///     chain policies and handler discovery rules that <see cref="PolecatIntegration" /> carries, plus
    ///     the ancillary-store frame provider. Called by both
    ///     <see cref="IntegrateWithWolverine(PolecatConfigurationExpression,Action{PolecatIntegration})" />
    ///     and the ancillary
    ///     <see cref="AncillaryWolverineOptionsPolecatExtensions.IntegrateWithWolverine{T}" />, whichever
    ///     the application calls first.
    /// </summary>
    /// <remarks>
    ///     GH-4462, the Polecat twin of GH-4456. This used to live inline in the main-store overload only,
    ///     which meant a host whose only Polecat stores were ancillary -- a modular monolith that gives
    ///     each bounded context its own store and has no main store because nothing needs one -- never got
    ///     <c>InsertFirstPersistenceStrategy&lt;PolecatPersistenceFrameProvider&gt;()</c>. The declarative
    ///     persistence attributes then fell through to the catch-all
    ///     <c>InMemoryPersistenceFrameProvider</c>, and the generated handler read its <c>[Entity]</c> out
    ///     of an in-memory dictionary that nothing ever populates: the entity was always null, the
    ///     not-null guard stopped the chain, and the handler never ran -- with no exception and nothing
    ///     logged.
    ///     <para>
    ///     Every registration here is idempotent (<c>TryAdd</c>, <c>TryAddEnumerable</c>, or guarded by
    ///     <see cref="FindPolecatIntegration" />) because a host with a main store <em>and</em> ancillary
    ///     stores reaches this from both directions, in either order.
    ///     </para>
    /// </remarks>
    internal static PolecatIntegration AddCorePolecatWiring(this IServiceCollection services,
        Action<PolecatIntegration>? configure)
    {
        var integration = services.FindPolecatIntegration();
        if (integration == null)
        {
            integration = new PolecatIntegration();

            configure?.Invoke(integration);

            services.AddSingleton(integration);
            services.AddSingleton<IWolverineExtension>(integration);
        }
        else
        {
            configure?.Invoke(integration);
        }

        services.TryAddEnumerable(ServiceDescriptor.Singleton<IWolverineExtension, MapEventTypeMessages>());

        // PolecatIntegration.Configure adds a PrimeScopedSessionFrame over this holder, so it has to be
        // registered wherever the integration is -- an ancillary-only host included (GH-4145).
        services.TryAddScoped<ScopedDocumentSessionHolder>();

        // GH-4570. The seam generated code calls to put a logical deduplication claim inside the Polecat
        // session's transaction. Registered here, alongside the frame provider that emits the call, so an
        // ancillary-only host gets it too.
        services.TryAddSingleton<IPolecatDeduplicator, PolecatDeduplicator>();

        // GH-3109: lets the provider-agnostic [Storage(typeof(IMyStore))] attribute route a handler to
        // a Polecat ancillary store by resolving this provider from the store marker type. Registered
        // here (not in PolecatIntegration.Configure) so the singleton is present in the codegen-time
        // container that StorageAttribute.Modify queries. TryAddEnumerable keeps it to one instance
        // even when multiple Polecat stores integrate.
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<Wolverine.Persistence.IAncillaryStoreFrameProvider, PolecatAncillaryStoreFrameProvider>());

        return integration;
    }

    // GH-4145: the scope-primed session (the outbox-enrolled session the handler is using), or null
    // outside a handler scope -- where PreferPrimedSession falls back to Polecat's own session factory.
    private static object? primedSession(IServiceProvider services)
    {
        return services.GetRequiredService<ScopedDocumentSessionHolder>().Session;
    }

    internal static IMessageStore BuildSqlServerMessageStore(
        string schemaName,
        IDocumentStore store,
        IWolverineRuntime runtime,
        ILogger<SqlServerMessageStore> logger)
    {
        var settings = new DatabaseSettings
        {
            SchemaName = schemaName,
            AutoCreate = AutoCreate.CreateOrUpdate,
            Role = MessageStoreRole.Main,
            ScheduledJobLockId = $"{schemaName}:scheduled-jobs".GetDeterministicHashCode(),
            ConnectionString = store.Options.ConnectionString,
            ConfigureConnection = PolecatConnectionCallback.For(store)
        };

        var sagaTypes = runtime.Services.GetServices<SagaTableDefinition>();
        return new SqlServerMessageStore(settings, runtime.Options.Durability, logger, sagaTypes);
    }

    // GH-3445: primary-store database-per-tenant. Mirrors the ancillary
    // BuildMultiTenantedMessageDatabase<T> and the Marten twin BuildMultiTenantedMessageDatabase, but
    // with Role.Main for the master store. The master holds tenant-neutral state (nodes, assignments,
    // dead letters) and each tenant's envelope tables live in that tenant's own SQL Server database via
    // PolecatMessageDatabaseSource.
    internal static IMessageStore BuildMultiTenantedMessageStore(
        string schemaName,
        IDocumentStore store,
        IWolverineRuntime runtime,
        string? masterDatabaseConnectionString)
    {
        var connectionString = masterDatabaseConnectionString ?? store.Options.ConnectionString;

        if (connectionString.IsEmpty())
        {
            throw new ArgumentOutOfRangeException(nameof(masterDatabaseConnectionString),
                $"Wolverine requires a main message store database even if the current Polecat tenancy model does not. Configure it via {nameof(PolecatIntegration)}.{nameof(PolecatIntegration.MainDatabaseConnectionString)} in the IntegrateWithWolverine() configuration.");
        }

        var masterSettings = new DatabaseSettings
        {
            SchemaName = schemaName,
            AutoCreate = AutoCreate.CreateOrUpdate,
            Role = MessageStoreRole.Main,
            CommandQueuesEnabled = true,
            ConnectionString = connectionString,
            ConfigureConnection = PolecatConnectionCallback.For(store)
        };

        var sagaTypes = runtime.Services.GetServices<SagaTableDefinition>();
        var main = new SqlServerMessageStore(masterSettings, runtime.Options.Durability,
            runtime.LoggerFactory.CreateLogger<SqlServerMessageStore>(), sagaTypes)
        {
            Name = "Main"
        };

        var source = new PolecatMessageDatabaseSource(schemaName, AutoCreate.CreateOrUpdate, store, runtime);

        main.Initialize(runtime);

        return new MultiTenantedMessageStore(main, runtime, source);
    }

    /// <summary>
    ///     Register a custom subscription that will process a batch of Polecat events at a time with
    ///     a user defined action
    /// </summary>
    public static PolecatConfigurationExpression SubscribeToEvents(
        this PolecatConfigurationExpression expression,
        IWolverineSubscription subscription)
    {
        expression.Services.SubscribeToEvents(subscription);
        return expression;
    }

    /// <summary>
    ///     Register a custom subscription that will process a batch of Polecat events at a time with
    ///     a user defined action
    /// </summary>
    public static IServiceCollection SubscribeToEvents(this IServiceCollection services,
        IWolverineSubscription subscription)
    {
        services.AddSingleton<IConfigurePolecat>(new SubscribeToEventsConfigurePolecat(subscription));
        return services;
    }

    /// <summary>
    ///     Register a custom subscription that will process a batch of Polecat events at a time with
    ///     a user defined action, resolved from the DI container
    /// </summary>
    public static PolecatConfigurationExpression SubscribeToEventsWithServices<T>(
        this PolecatConfigurationExpression expression, ServiceLifetime lifetime)
        where T : class, IWolverineSubscription
    {
        expression.Services.SubscribeToEventsWithServices<T>(lifetime);
        return expression;
    }

    /// <summary>
    ///     Register a custom subscription that will process a batch of Polecat events at a time with
    ///     a user defined action, resolved from the DI container
    /// </summary>
    public static IServiceCollection SubscribeToEventsWithServices<T>(this IServiceCollection services,
        ServiceLifetime lifetime)
        where T : class, IWolverineSubscription
    {
        switch (lifetime)
        {
            case ServiceLifetime.Singleton:
                services.AddSingleton<T>();
                services.AddSingleton<IConfigurePolecat>(new SubscribeToEventsWithServicesConfigurePolecat<T>(true));
                break;

            default:
                services.AddScoped<T>();
                services.AddSingleton<IConfigurePolecat>(new SubscribeToEventsWithServicesConfigurePolecat<T>(false));
                break;
        }

        return services;
    }

    /// <summary>
    ///     Create a subscription for Polecat events to be processed in strict order by Wolverine
    /// </summary>
    /// <param name="expression"></param>
    /// <param name="subscriptionName">Descriptive name for this event subscription for tracking with Polecat</param>
    /// <param name="configure">Fine tune the asynchronous daemon behavior of this subscription</param>
    public static PolecatConfigurationExpression ProcessEventsWithWolverineHandlersInStrictOrder(
        this PolecatConfigurationExpression expression,
        string subscriptionName, Action<ISubscriptionOptions>? configure = null)
    {
        expression.Services.ProcessEventsWithWolverineHandlersInStrictOrder(subscriptionName, configure);
        return expression;
    }

    /// <summary>
    ///     Create a subscription for Polecat events to be processed in strict order by Wolverine
    /// </summary>
    /// <param name="services"></param>
    /// <param name="subscriptionName">Descriptive name for this event subscription for tracking with Polecat</param>
    /// <param name="configure">Fine tune the asynchronous daemon behavior of this subscription</param>
    public static IServiceCollection ProcessEventsWithWolverineHandlersInStrictOrder(this IServiceCollection services,
        string subscriptionName, Action<ISubscriptionOptions>? configure)
    {
        if (subscriptionName.IsEmpty())
        {
            throw new ArgumentNullException(nameof(subscriptionName));
        }

        services.AddSingleton<IConfigurePolecat>(
            new ProcessEventsInStrictOrderConfigurePolecat(subscriptionName, configure));

        return services;
    }

    /// <summary>
    ///     Relay events captured by Polecat to Wolverine message publishing
    /// </summary>
    /// <param name="expression"></param>
    /// <param name="subscriptionName">Descriptive name for this event subscription for tracking with Polecat</param>
    /// <param name="configure">Fine tune the relay behavior and event type filtering</param>
    public static PolecatConfigurationExpression PublishEventsToWolverine(
        this PolecatConfigurationExpression expression,
        string subscriptionName, Action<IPublishingRelay>? configure = null)
    {
        expression.Services.PublishEventsToWolverine(subscriptionName, configure);
        return expression;
    }

    /// <summary>
    ///     Relay events captured by Polecat to Wolverine message publishing
    /// </summary>
    /// <param name="services"></param>
    /// <param name="subscriptionName">Descriptive name for this event subscription for tracking with Polecat</param>
    /// <param name="configure">Fine tune the relay behavior and event type filtering</param>
    public static IServiceCollection PublishEventsToWolverine(this IServiceCollection services,
        string subscriptionName, Action<IPublishingRelay>? configure)
    {
        if (subscriptionName.IsEmpty())
        {
            throw new ArgumentNullException(nameof(subscriptionName));
        }

        services.AddSingleton<IConfigurePolecat>(
            new PublishEventsToWolverineConfigurePolecat(subscriptionName, configure));

        return services;
    }

    internal static PolecatIntegration? FindPolecatIntegration(this IServiceCollection services)
    {
        var descriptor = services.FirstOrDefault(x =>
            x.ServiceType == typeof(IWolverineExtension) && x.ImplementationInstance is PolecatIntegration);

        return descriptor?.ImplementationInstance as PolecatIntegration;
    }
}

internal class SubscribeToEventsConfigurePolecat : IConfigurePolecat
{
    private readonly IWolverineSubscription _subscription;

    public SubscribeToEventsConfigurePolecat(IWolverineSubscription subscription)
    {
        _subscription = subscription;
    }

    public void Configure(IServiceProvider services, StoreOptions options)
    {
        var runtime = services.GetRequiredService<IWolverineRuntime>();
        options.Projections.Subscribe(new WolverineSubscriptionRunner(_subscription, runtime));
    }
}

internal class SubscribeToEventsWithServicesConfigurePolecat<T> : IConfigurePolecat
    where T : class, IWolverineSubscription
{
    private readonly bool _isSingleton;

    public SubscribeToEventsWithServicesConfigurePolecat(bool isSingleton)
    {
        _isSingleton = isSingleton;
    }

    public void Configure(IServiceProvider services, StoreOptions options)
    {
        var runtime = services.GetRequiredService<IWolverineRuntime>();

        if (_isSingleton)
        {
            var subscription = services.GetRequiredService<T>();
            options.Projections.Subscribe(new WolverineSubscriptionRunner(subscription, runtime));
        }
        else
        {
            options.Projections.Subscribe(new ScopedWolverineSubscriptionRunner<T>(services, runtime));
        }
    }
}

internal class ProcessEventsInStrictOrderConfigurePolecat : IConfigurePolecat
{
    private readonly string _subscriptionName;
    private readonly Action<ISubscriptionOptions>? _configure;

    public ProcessEventsInStrictOrderConfigurePolecat(string subscriptionName, Action<ISubscriptionOptions>? configure)
    {
        _subscriptionName = subscriptionName;
        _configure = configure;
    }

    public void Configure(IServiceProvider services, StoreOptions options)
    {
        var runtime = services.GetRequiredService<IWolverineRuntime>();

        var invoker = new InlineInvoker(_subscriptionName, runtime);
        var subscription = new WolverineSubscriptionRunner(invoker, runtime);

        _configure?.Invoke(subscription);

        options.Projections.Subscribe(subscription);
    }
}

internal class PublishEventsToWolverineConfigurePolecat : IConfigurePolecat
{
    private readonly string _subscriptionName;
    private readonly Action<IPublishingRelay>? _configure;

    public PublishEventsToWolverineConfigurePolecat(string subscriptionName, Action<IPublishingRelay>? configure)
    {
        _subscriptionName = subscriptionName;
        _configure = configure;
    }

    public void Configure(IServiceProvider services, StoreOptions options)
    {
        var runtime = services.GetRequiredService<IWolverineRuntime>();

        var relay = new PublishingRelay(_subscriptionName);
        _configure?.Invoke(relay);

        var subscription = new WolverineSubscriptionRunner(relay, runtime);

        options.Projections.Subscribe(subscription);
    }
}
