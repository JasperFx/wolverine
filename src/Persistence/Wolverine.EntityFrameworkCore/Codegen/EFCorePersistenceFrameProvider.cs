using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using ImTools;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.EntityFrameworkCore.Internals;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Deduplication;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Util;

namespace Wolverine.EntityFrameworkCore.Codegen;

// ReSharper disable once InconsistentNaming
//
// AOT note (#2746): This whole class is the EF Core codegen frame provider.
// Every site here closes generic helper types (ApplyAncillaryStoreFrame<>,
// CreateTenantedDbContext<>, EfCoreStorageActionApplier.ApplyAction<,>,
// IDbContextBuilder<>) over runtime saga / entity / DbContext types at
// codegen time, or reflectively walks DbContext type members to discover
// SaveChangesAsync / Version / etc. AOT-clean apps run pre-generated
// frames in TypeLoadMode.Static and bypass this class entirely; Dynamic-
// mode codegen consumers preserve their saga / DbContext types via
// TrimmerRootDescriptor. Same chunk P (saga frame providers) pattern.
[UnconditionalSuppressMessage("Trimming", "IL2026",
    Justification = "EFCore codegen frame provider — Dynamic-mode codegen path; AOT consumers run pre-generated frames in TypeLoadMode.Static. See AOT guide.")]
[UnconditionalSuppressMessage("Trimming", "IL2067",
    Justification = "EFCore codegen frame provider — entity / DbContext types statically rooted via persistence registration. See AOT guide.")]
[UnconditionalSuppressMessage("Trimming", "IL2075",
    Justification = "EFCore codegen frame provider — DbContext.SaveChangesAsync etc. lookups on statically-rooted DbContext types. See AOT guide.")]
[UnconditionalSuppressMessage("Trimming", "IL2060",
    Justification = "EFCore codegen frame provider — MakeGenericMethod over EfCoreStorageActionApplier's helpers, closed at codegen time over entity / DbContext types mapped in a registered DbContext. See AOT guide.")]
[UnconditionalSuppressMessage("AOT", "IL3050",
    Justification = "EFCore codegen frame provider — closed generics over runtime DbContext / entity types at codegen time. See AOT guide.")]
internal partial class EFCorePersistenceFrameProvider : IPersistenceFrameProvider, IActorPersistenceSupport
{
    /// <summary>
    ///     GH-5572. Completed sagas can be retained, as long as the DbContext maps <see cref="Saga.CompletedAt" />:
    ///     otherwise the completion would not be saved and the saga would be handled again.
    /// </summary>
    public SagaRetentionSupport SagaRetentionSupportFor(Type sagaType, IServiceContainer container)
    {
        var dbContextType = DetermineDbContextType(sagaType, container);

        using var nested = container.Services.CreateScope();
        var context = resolveDbContext(nested, dbContextType);
        if (context.Model.FindEntityType(sagaType)?.FindProperty(nameof(Saga.CompletedAt)) is null)
        {
            throw new InvalidSagaException(
                $"Completed sagas of type {sagaType.FullNameInCode()} are retained, but {nameof(Saga.CompletedAt)} is not mapped for it in DbContext {dbContextType.FullNameInCode()}. Map the property (and add a migration) to retain completed sagas.");
        }

        return SagaRetentionSupport.Supported;
    }

    /// <summary>
    ///     GH-6740. <see cref="Saga.SagaLinks" /> is [NotMapped] unless the DbContext calls <c>MapSagaLinks()</c>. Without
    ///     it nothing failed: a reloaded child never reported to its parent, a reloaded parent forgot its children, and
    ///     the workflow stalled with no error.
    /// </summary>
    public void AssertSagaLinksAreStored(Type sagaType, IServiceContainer container)
    {
        var dbContextType = DetermineDbContextType(sagaType, container);

        using var nested = container.Services.CreateScope();
        var context = resolveDbContext(nested, dbContextType);
        if (context.Model.FindEntityType(sagaType)?.FindProperty(nameof(Saga.SagaLinks)) is null)
        {
            throw new InvalidSagaException(
                $"Saga type {sagaType.FullNameInCode()} takes part in parent/child saga links, but {nameof(Saga.SagaLinks)} is not mapped for it in DbContext {dbContextType.FullNameInCode()}, so the links would be lost every time the saga is saved and the workflow would stall. Call {nameof(CompensatingSagaMapping.MapSagaLinks)}() on the saga's entity in {dbContextType.NameInCode()}.OnModelCreating(), and add a migration.");
        }
    }

    public const string UsingEfCoreTransaction = "uses_efcore_transaction";
    public const string TransactionModeKey = "TransactionMiddlewareMode";
    private ImHashMap<Type, Type?> _dbContextTypes = ImHashMap<Type, Type?>.Empty;
    private ImHashMap<Type, Type> _abstractions = ImHashMap<Type, Type>.Empty;
    private ImHashMap<Type, bool> _retryingExecutionStrategies = ImHashMap<Type, bool>.Empty;

    public TransactionMiddlewareMode DefaultMode { get; set; } = TransactionMiddlewareMode.Eager;

    /// <summary>
    ///     Global default isolation level for the explicit transaction Eager mode opens. Null means
    ///     "let the database provider choose", the behavior before this existed.
    /// </summary>
    public System.Data.IsolationLevel? DefaultIsolationLevel { get; set; }

    /// <summary>
    ///     Resolves the isolation level for a chain: the chain tag (set by TransactionalAttribute.Modify),
    ///     then a [Transactional] attribute read directly, then <see cref="DefaultIsolationLevel" />.
    /// </summary>
    internal System.Data.IsolationLevel? ResolveIsolationLevel(IChain chain)
    {
        if (chain.Tags.TryGetValue(TransactionalAttribute.IsolationLevelKey, out var level))
        {
            return (System.Data.IsolationLevel)level;
        }

        foreach (var call in chain.HandlerCalls())
        {
            var methodAttr = call.Method.GetCustomAttribute<TransactionalAttribute>();
            if (methodAttr is { IsIsolationLevelExplicitlySet: true })
            {
                return methodAttr.IsolationLevel;
            }

            var typeAttr = call.HandlerType.GetCustomAttribute<TransactionalAttribute>();
            if (typeAttr is { IsIsolationLevelExplicitlySet: true })
            {
                return typeAttr.IsolationLevel;
            }
        }

        return DefaultIsolationLevel;
    }

    public void RegisterAbstraction(Type abstractionType, Type dbContextType)
    {
        _abstractions = _abstractions.AddOrUpdate(abstractionType, dbContextType);
    }

    /// <summary>
    /// True when <paramref name="type"/> is a DbContext abstraction registered via
    /// <c>WithDbContextAbstraction&lt;TAbstraction, TDbContext&gt;()</c>. Lets the EF Core
    /// <see cref="Wolverine.Persistence.IAncillaryStoreFrameProvider"/> accept a <c>[Storage(typeof(abstraction))]</c>
    /// designation without depending on this provider's private abstraction map.
    /// </summary>
    internal bool IsRegisteredAbstraction(Type type) => _abstractions.Contains(type);

    public bool CanPersist(Type entityType, IServiceContainer container, out Type persistenceService)
    {
        var dbContextType = TryDetermineDbContextType(entityType, container);
        persistenceService = dbContextType!;
        return dbContextType != null;
    }
    
    public Frame[] DetermineFrameToNullOutMaybeSoftDeleted(Variable entity) => [];

    [UnconditionalSuppressMessage("Trimming", "IL2072",
        Justification = "Variable.VariableType returns the spec type without DAM annotation. FindInterfaceThatCloses inspects the generic-interface graph for IQueryPlan<,> / IBatchQueryPlan<,>; user spec types are statically rooted by handler discovery and preserved by their registration.")]
    public bool TryBuildFetchSpecificationFrame(
        Variable specVariable,
        IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame,
        [NotNullWhen(true)] out Variable? result)
    {
        if (specVariable is null)
        {
            frame = null;
            result = null;
            return false;
        }

        var specType = specVariable.VariableType;

        // Wolverine.EntityFrameworkCore spec shapes: IQueryPlan<TDbContext, TResult>
        // or IBatchQueryPlan<TDbContext, TResult>, both in Wolverine.EntityFrameworkCore namespace.
        var batchPlan = specType.FindInterfaceThatCloses(typeof(IBatchQueryPlan<,>));
        var queryPlan = specType.FindInterfaceThatCloses(typeof(IQueryPlan<,>));

        var isEfBatchPlan = batchPlan is not null
                            && batchPlan.Namespace == typeof(IBatchQueryPlan<,>).Namespace;
        var isEfPlan = queryPlan is not null
                       && queryPlan.Namespace == typeof(IQueryPlan<,>).Namespace;

        if (!isEfBatchPlan && !isEfPlan)
        {
            frame = null;
            result = null;
            return false;
        }

        var fetch = new FetchSpecificationFrame(specVariable);
        frame = fetch;
        result = fetch.Result;
        return true;
    }

    public Type DetermineSagaIdType(Type sagaType, IServiceContainer container)
    {
        var dbContextType = DetermineDbContextType(sagaType, container);
        using var nested = container.Services.CreateScope();
        var context = (DbContext)nested.ServiceProvider.GetRequiredService(dbContextType);
        var config = context.Model.FindEntityType(sagaType);
        if (config == null)
        {
            throw new InvalidOperationException(
                $"Could not find entity configuration for {sagaType.FullNameInCode()} in DbContext {context}");
        }

        var key = config.FindPrimaryKey()
                  ?? throw new InvalidOperationException(
                      $"No known primary key for {sagaType.FullNameInCode()} in DbContext {context}");

        // GH-3542. A partitioned conjoined saga's primary key is a real composite (Id, TenantId), so
        // GetKeyType() no longer describes the saga's OWN identity -- and the saga id is what the message
        // carries and what the handler names. Taking the composite type here makes the whole saga pipeline
        // treat the tenant as part of the id the message supplies, which surfaces as the saga id being
        // assigned into TenantId and a CrossTenantWriteException naming a Guid as the tenant. The tenant is
        // supplied by the ambient context rather than by the message, so it is excluded here and re-joined
        // in LoadEntityFrame.
        var identityProperties = key.Properties
            .Where(x => x.Name != nameof(IHasTenantId.TenantId))
            .ToArray();

        if (identityProperties.Length == 1 && key.Properties.Count > 1)
        {
            return identityProperties[0].ClrType;
        }

        return key.GetKeyType();
    }

    /// <summary>
    ///     GH-6552. The property EF Core maps as the primary key of <paramref name="entityType" />, leaving out the
    ///     <c>TenantId</c> of a partitioned conjoined key as <see cref="DetermineSagaIdType" /> does. Null for a
    ///     composite key, a shadow key property or an entity the DbContext does not map.
    /// </summary>
    public MemberInfo? DetermineIdentityMember(Type entityType, IChain chain, IServiceContainer container)
    {
        try
        {
            var dbContextType = DetermineDbContextType(entityType, container);
            using var nested = container.Services.CreateScope();
            var context = (DbContext)nested.ServiceProvider.GetRequiredService(dbContextType);
            var key = context.Model.FindEntityType(entityType)?.FindPrimaryKey();
            if (key == null) return null;

            var identityProperties = key.Properties
                .Where(x => x.Name != nameof(IHasTenantId.TenantId))
                .ToArray();

            return identityProperties.Length == 1
                ? (MemberInfo?)identityProperties[0].PropertyInfo ?? identityProperties[0].FieldInfo
                : null;
        }
        catch (Exception)
        {
            // Diagnostic only: DetermineSagaIdType and the load frame report an unmapped entity
            return null;
        }
    }

    public bool TryBuildAllFrame(Type entityType, IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame,
        [NotNullWhen(true)] out Variable? result)
    {
        var all = new AllFrame(DetermineDbContextType(entityType, container), entityType);
        frame = all;
        result = all.Result;
        return true;
    }

    public bool TryBuildFirstOrDefaultFrame(Type entityType, IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame,
        [NotNullWhen(true)] out Variable? result)
    {
        var dbContextType = DetermineDbContextType(entityType, container);
        var first = new FirstOrDefaultFrame(dbContextType, entityType);
        frame = first;
        result = first.Result;
        return true;
    }

    public bool TryBuildQueryableFrame(Type elementType, IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame,
        [NotNullWhen(true)] out Variable? result)
    {
        var queryable = new QueryableFrame(DetermineDbContextType(elementType, container), elementType);
        frame = queryable;
        result = queryable.Result;
        return true;
    }

    public Frame DetermineLoadFrame(IServiceContainer container, Type sagaType, Variable sagaId)
    {
        var dbContextType = DetermineDbContextType(sagaType, container);
        return new LoadEntityFrame(dbContextType, sagaType, sagaId);
    }

    /// <summary>
    ///     The <c>[FromEfCore]</c> load frame for a parameter that asked for <c>AsNoTracking</c> or eager
    ///     <c>Include</c> paths. Validates every request against the EF Core model at CODEGEN time and throws if
    ///     any of it cannot be honored, because the alternative — quietly emitting the plain
    ///     <c>FindAsync</c> load and dropping the request — produces a handler that looks correct, compiles, runs,
    ///     and hands back an entity with unpopulated navigations.
    /// </summary>
    /// <param name="usage">
    ///     How to name the offending declaration in an exception, supplied by the attribute because only it knows
    ///     which parameter and method are involved.
    /// </param>
    internal Frame DetermineLoadFrameWithQueryOptions(IServiceContainer container, Type entityType, Variable id,
        string[] includes, bool asNoTracking, string usage)
    {
        var dbContextType = DetermineDbContextType(entityType, container);

        using var nested = container.Services.CreateScope();
        var context = resolveDbContext(nested, dbContextType);

        var efEntityType = context.Model.FindEntityType(entityType);
        if (efEntityType == null)
        {
            throw new InvalidOperationException(
                $"{usage} cannot be honored. {entityType.FullNameInCode()} is not mapped in DbContext {dbContextType.FullNameInCode()}.");
        }

        var key = efEntityType.FindPrimaryKey();
        if (key == null)
        {
            throw new InvalidOperationException(
                $"{usage} cannot be honored. {entityType.FullNameInCode()} has no primary key in DbContext {dbContextType.FullNameInCode()}.");
        }

        // FindAsync takes params object[] and copes with a composite key; the FirstOrDefaultAsync form that
        // Include and AsNoTracking require needs a single-valued identity to compare against, and [Entity]
        // only ever discovers one identity variable anyway.
        if (key.Properties.Count > 1)
        {
            throw new InvalidOperationException(
                $"{usage} cannot be honored. {entityType.FullNameInCode()} has a composite primary key ({key.Properties.Select(x => x.Name).Join(", ")}), and eager loading or no-tracking requires a single-valued key to query on.");
        }

        foreach (var include in includes)
        {
            validateIncludePath(efEntityType, include, usage);
        }

        var keyProperty = key.Properties[0];
        return new LoadEntityWithQueryOptionsFrame(dbContextType, entityType, id, keyProperty.Name,
            keyProperty.ClrType, includes, asNoTracking);
    }

    private static DbContext resolveDbContext(IServiceScope scope, Type dbContextType)
    {
        var service = scope.ServiceProvider.GetRequiredService(dbContextType);

        // Multi-tenanted registrations resolve through a builder rather than the DbContext itself
        return service is IDbContextBuilder builder ? builder.BuildForMain() : (DbContext)service;
    }

    /// <summary>
    ///     Walks a dotted <c>Include</c> path against the EF Core model. EF's string overload is what makes a
    ///     <c>ThenInclude</c> chain expressible in an attribute argument at all, but it also means a typo is a
    ///     runtime <c>InvalidOperationException</c> on the first message handled rather than a compile error. This
    ///     moves that failure back to codegen and names the alternatives.
    /// </summary>
    private static void validateIncludePath(Microsoft.EntityFrameworkCore.Metadata.IEntityType root, string path,
        string usage)
    {
        if (path.IsEmpty() || path.Trim().Length == 0)
        {
            throw new InvalidOperationException($"{usage} declares an empty Include path.");
        }

        var current = root;
        foreach (var segment in path.Split('.'))
        {
            Microsoft.EntityFrameworkCore.Metadata.INavigationBase? navigation = current.FindNavigation(segment);
            navigation ??= current.FindSkipNavigation(segment);

            if (navigation == null)
            {
                var available = current.GetNavigations().Select(x => x.Name)
                    .Concat(current.GetSkipNavigations().Select(x => x.Name)).ToArray();

                var choices = available.Any()
                    ? "Known navigations there are: " + available.Join(", ") + "."
                    : "That type has no navigation properties at all.";

                throw new InvalidOperationException(
                    $"{usage} asks to Include \"{path}\", but \"{segment}\" is not a navigation property on {current.ClrType.FullNameInCode()}. {choices}");
            }

            current = navigation.TargetEntityType;
        }
    }

    public Frame DetermineInsertFrame(Variable saga, IServiceContainer container)
    {
        var dbContextType = DetermineDbContextType(saga.VariableType, container);
        return new DbContextOperationFrame(dbContextType, saga, nameof(DbContext.Add));
    }

    public Frame CommitUnitOfWorkFrame(Variable saga, IServiceContainer container)
    {
        var dbContextType = DetermineDbContextType(saga.VariableType, container);
        var method =
            dbContextType.GetMethod(nameof(DbContext.SaveChangesAsync), [typeof(CancellationToken)]);

        var call = new MethodCall(dbContextType, method!);
        call.CommentText = "Committing any pending entity changes to the database";
        call.ReturnVariable!.OverrideName(call.ReturnVariable.Usage + "1");

        return new WrapSagaConcurrencyException(saga, call);
    }

    public Frame DetermineUpdateFrame(Variable saga, IServiceContainer container)
    {
        var version = saga.VariableType.GetProperty("Version");
        if (version == null || !(version.CanRead && version.CanWrite))
        {
            return new CommentFrame("No explicit update necessary with EF Core without a Version property");
        }

        var dbContextType = DetermineDbContextType(saga.VariableType, container);
        return new IncrementSagaVersionIfNecessary(dbContextType, saga);
    }

    /// <summary>
    ///     GH-4613. Unlike the saga above, an entity returned as <c>Update&lt;T&gt;</c> is not something
    ///     Wolverine loaded, so the DbContext may never have seen it -- and change tracking cannot save
    ///     what it is not tracking. Attach it through the same helper the
    ///     <c>IStorageAction&lt;T&gt;</c> path already used, so the two return types become literally the
    ///     same generated call.
    /// </summary>
    /// <remarks>
    ///     Deliberately no <see cref="IncrementSagaVersionIfNecessary" /> here, even for a type that has a
    ///     read/write <c>Version</c> property. The saga convention of bumping <c>Version</c> belongs to a
    ///     saga chain that loaded the saga and holds the version it read; the <c>IStorageAction&lt;T&gt;</c>
    ///     path never bumped it, and this issue is precisely the report that the two paths must agree.
    ///     <c>SagaChain</c> still goes through <see cref="DetermineUpdateFrame" />, so EF Core saga
    ///     optimistic concurrency is untouched.
    /// </remarks>
    public Frame DetermineStorageUpdateFrame(Variable entity, IServiceContainer container)
    {
        return applierCall(nameof(EfCoreStorageActionApplier.UpdateAsync), entity, container);
    }

    /// <summary>
    ///     Builds a call to one of <see cref="EfCoreStorageActionApplier" />'s entity-level helpers, so the
    ///     <c>Update&lt;T&gt;</c> / <c>Store&lt;T&gt;</c> return types and the
    ///     <c>IStorageAction&lt;T&gt;</c> return type run literally the same code. GH-4613 was the two
    ///     paths quietly disagreeing.
    /// </summary>
    private MethodCall applierCall(string methodName, Variable entity, IServiceContainer container)
    {
        var dbContextType = DetermineDbContextType(entity.VariableType, container);

        var method = typeof(EfCoreStorageActionApplier).GetMethod(methodName)!
            .MakeGenericMethod(entity.VariableType, dbContextType);

        var call = new MethodCall(typeof(EfCoreStorageActionApplier), method);
        call.Arguments[1] = entity;

        return call;
    }

    public Frame DetermineDeleteFrame(Variable sagaId, Variable saga, IServiceContainer container)
    {
        var dbContextType = DetermineDbContextType(saga.VariableType, container);
        return new DbContextOperationFrame(dbContextType, saga, nameof(DbContext.Remove));
    }

    public Frame DetermineDeleteFrame(Variable variable, IServiceContainer container)
    {
        return DetermineDeleteFrame(null!, variable, container);
    }

    public Frame DetermineStorageActionFrame(Type entityType, Variable action, IServiceContainer container)
    {
        var dbContextType = DetermineDbContextType(entityType, container);
        
        var method = typeof(EfCoreStorageActionApplier).GetMethod("ApplyAction")!
            .MakeGenericMethod(entityType, dbContextType);

        var call = new MethodCall(typeof(EfCoreStorageActionApplier), method);
        call.Arguments[1] = action;

        return call;
    }

    /// <summary>
    ///     GH-4629. Apply a whole <c>UnitOfWork&lt;T&gt;</c> through one call, so the <c>Store</c>
    ///     existence checks become a single <c>WHERE key IN (...)</c> instead of a <c>FindAsync</c>
    ///     round trip per entity. See <see cref="EfCoreStorageActionApplier.ApplyActionsAsync{TEntity,TDbContext}" />.
    /// </summary>
    public bool TryBuildUnitOfWorkFrame(Type entityType, Variable unitOfWork, IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame)
    {
        // The batch query needs DbContext.Set<TEntity>(), which is class-constrained
        if (!entityType.IsClass)
        {
            frame = null;
            return false;
        }

        var dbContextType = DetermineDbContextType(entityType, container);

        var method = typeof(EfCoreStorageActionApplier).GetMethod(nameof(EfCoreStorageActionApplier.ApplyActionsAsync))!
            .MakeGenericMethod(entityType, dbContextType);

        var call = new MethodCall(typeof(EfCoreStorageActionApplier), method);
        call.Arguments[1] = unitOfWork;

        frame = call;
        return true;
    }

    /// <summary>
    ///     GH-4613. Only <c>Store&lt;T&gt;.BuildFrame</c> reaches this, so it is always an entity the
    ///     handler returned. It used to forward to <see cref="DetermineUpdateFrame" />, which meant a
    ///     comment frame for any type without a <c>Version</c> property -- <c>Storage.Store()</c> did
    ///     nothing at all on EF Core, including for the new-entity case the operations guide documents.
    /// </summary>
    public Frame DetermineStoreFrame(Variable saga, IServiceContainer container)
    {
        return applierCall(nameof(EfCoreStorageActionApplier.StoreAsync), saga, container);
    }

    /// <summary>
    ///     GH-5731 / GH-5732. Point the MessageContext at the ancillary store the DbContext is enrolled in AHEAD of
    ///     every frame this provider added, which all go in at index 0. Inserted first, as it used to be, it ended up
    ///     after them, so the EfCoreEnvelopeTransaction those frames build saw the main store.
    /// </summary>
    private static void applyAncillaryStoreFirst(IChain chain, IServiceContainer container, Type dbContextType)
    {
        var runtime = container.Services.GetRequiredService<IWolverineRuntime>();
        if (!runtime.Stores.HasAncillaryStoreFor(dbContextType)) return;

        var frame = typeof(ApplyAncillaryStoreFrame<>).CloseAndBuildAs<Frame>(dbContextType);
        chain.Middleware.Insert(0, frame);
    }

    public void ApplyTransactionSupport(IChain chain, IServiceContainer container)
    {
        if (chain.Tags.ContainsKey(UsingEfCoreTransaction)) return;
        chain.Tags.Add(UsingEfCoreTransaction, true);

        var dbContextType = DetermineDbContextType(chain, container);

        var mode = ResolveEffectiveMode(chain);

        var enrolledInTransaction = false;
        var multiTenantTransaction = false;
        var tenantedLightweight = false;
        var lightweightEnlisted = false;
        if (mode == TransactionMiddlewareMode.Eager)
        {
            assertNoRetryingExecutionStrategy(chain, container, dbContextType);

            if (isMultiTenanted(container, dbContextType))
            {
                var createContext = createTenantedDbContext(chain, container, dbContextType);

                chain.Middleware.Insert(0, createContext);
                chain.Middleware.Insert(0, new StartDatabaseTransactionForDbContext(dbContextType, chain.Idempotency, ResolveIsolationLevel(chain)));
                multiTenantTransaction = true;
            }
            else
            {
                chain.Middleware.Insert(0, new EnrollDbContextInTransaction(dbContextType, chain.Idempotency, ResolveIsolationLevel(chain)));
                enrolledInTransaction = true;
            }
        }
        else if (isMultiTenanted(container, dbContextType))
        {
            // GH-4611: Lightweight mode never took the multi-tenanted branch at all, so the DbContext was
            // resolved from the container -- where the only registration is the one marked "STRICTLY FOR
            // EF CORE MIGRATIONS", built through BuildForMain() and therefore pinned to *DEFAULT*. Writes
            // were stamped with the default tenant sentinel and readable by every tenant. Build it
            // through the tenant builder here too, just without the explicit BeginTransactionAsync that
            // Eager mode adds (SaveChanges' implicit transaction covers the write, and skipping the
            // explicit begin keeps this compatible with EnableRetryOnFailure -- same reasoning as
            // EnlistDbContextInOutbox below).
            //
            // This also closes the second half of GH-4611 for free: BuildAndEnrollAsync enlists the
            // MessageContext in the outbox, which is exactly what the GH-3291 branch below does for a
            // non-tenanted DbContext, and why that branch's old !isMultiTenanted guard is gone.
            chain.Middleware.Insert(0, createTenantedDbContext(chain, container, dbContextType));
            tenantedLightweight = true;
        }
        else if (isHttpChain(chain)
                 && chain.ShouldFlushOutgoingMessages()
                 && hasDatabaseBackedMessagePersistence(container))
        {
            // GH-3291: A Wolverine.Http endpoint has no incoming envelope, so - unlike a message handler,
            // whose MessageContext is enlisted by MessageContext.ReadEnvelope at runtime - its
            // MessageContext.Transaction stays null in Lightweight mode. Cascaded messages would then be
            // sent immediately, before the SaveChangesAsync postprocessor commits, silently dropping the
            // transactional-outbox guarantee for HTTP endpoints. Enroll the DbContext in the outbox
            // WITHOUT an explicit BeginTransactionAsync (SaveChanges' implicit transaction covers the
            // write, and skipping the explicit begin keeps this compatible with EF Core's
            // EnableRetryOnFailure). Setting enrolledInTransaction = true makes the code below add the
            // CommitEfCoreEnvelopeTransaction postprocessor (which flushes after commit) instead of a
            // standalone, pre-commit FlushOutgoingMessages.
            //
            // GH-3358: deliberately NOT gated on chain.RequiresOutbox(). HttpChain.RequiresOutbox() only
            // reflects an injected IMessageBus/IMessageContext dependency - an endpoint that injects the
            // DbContext and cascades purely through its return tuple can never satisfy it, and its
            // cascades were dispatched pre-commit all the same. Enlisting an endpoint that turns out not
            // to cascade anything is a no-op flush at commit time, so over-enlisting is safe; the
            // message-database guard above keeps persistence-less applications on send-now.
            chain.Middleware.Insert(0, new EnlistDbContextInOutbox(dbContextType));
            enrolledInTransaction = true;
        }
        else if (!isHttpChain(chain) && chain.RequiresOutbox() && hasDatabaseBackedMessagePersistence(container))
        {
            // GH-4630: the message-handler counterpart of the GH-3291 branch above. The old comment there
            // said "message handlers are unaffected", which was true of the symptom it described -- a
            // handler's MessageContext IS enlisted at runtime (as ITSELF, MessageContext.cs ReadEnvelope),
            // so its cascades buffer instead of being sent early. What it is NOT is atomic: a
            // MessageContext-as-transaction writes each envelope with Envelope.StoreAndForwardAsync(), a
            // separate database write that the handler's own SaveChangesAsync neither covers nor knows
            // about. Crash between the two and the entity exists with no message to show for it, which is
            // exactly the guarantee operations.md advertises.
            //
            // Enlisting the DbContext instead puts the envelope rows in the handler's unit of work. Same
            // guards as the HTTP branch: without database-backed message persistence there is no outbox
            // to protect and EfCoreEnvelopeTransaction's constructor would throw on every message.
            // HandlerChain.RequiresOutbox() is always true, so the call is documentation of intent more
            // than a filter -- but a chain type that says otherwise should be believed.
            //
            // Unlike the HTTP branch this does NOT set enrolledInTransaction, because
            // CommitEfCoreEnvelopeTransaction would drag EfCoreEnvelopeTransaction.CommitAsync's inbox
            // bookkeeping onto a path that has no transaction for it to run in. A message handler's inbox
            // row is the pipeline's business; all this path owes the outbox is the scrape and a save.
            chain.Middleware.Insert(0, new EnlistDbContextInOutbox(dbContextType, chain.Idempotency));
            lightweightEnlisted = true;
        }

        var abstractionType = chain.ServiceDependencies(container, Type.EmptyTypes).FirstOrDefault(x => _abstractions.Contains(x));
        if (abstractionType != null && !isMultiTenanted(container, dbContextType))
        {
            chain.Middleware.Insert(0, new CastDbContextFrame(abstractionType, dbContextType));
        }

        applyAncillaryStoreFirst(chain, container, dbContextType);

        var saveChangesAsync =
            dbContextType.GetMethod(nameof(DbContext.SaveChangesAsync), [typeof(CancellationToken)]);

        var call = new SaveChangesCall(dbContextType, saveChangesAsync!)
        {
            CommentText = "Added by EF Core Transaction Middleware"
        };

        chain.Postprocessors.Add(call);

        applyEagerCommitOrLightweightFlush(chain, mode, enrolledInTransaction, multiTenantTransaction, dbContextType,
            tenantedLightweight, lightweightEnlisted, call);
    }

    // Eager mode wraps the rest of the chain in a transaction middleware's try/catch. The commit +
    // outbox flush is emitted as a postprocessor added here (right after SaveChanges), rather than at
    // the end of the wrap, so it runs BEFORE the response writer that Wolverine.Http appends to
    // Postprocessors during codegen. That keeps the transaction commit + MessageContext flush ahead of
    // the HTTP response (GH-2917), while still committing AFTER SaveChanges and flushing AFTER the
    // commit - so it does NOT reintroduce the flush-before-commit stranding bug (see
    // Wolverine.Http.Tests/Bug_efcore_outbox_flush_before_commit.cs).
    //
    //  - Single DbContext (EnrollDbContextInTransaction): commit via the enlisted EfCoreEnvelopeTransaction,
    //    then flush.
    //  - Multi-tenant (StartDatabaseTransactionForDbContext): commit the DbContext transaction directly,
    //    then flush the MessageContext.
    //  - Multi-tenant in Lightweight mode (CreateTenantedDbContext with no BeginTransactionAsync,
    //    GH-4611): nothing to commit, but BuildAndEnrollAsync did enlist the outbox, so the buffered
    //    cascades need a flush of their own after SaveChanges.
    //  - Lightweight message handler with an enlisted DbContext (GH-4630): the pipeline does the flush,
    //    so this only owes the scrape + the save that persists what the scrape produced.
    //  - Lightweight mode (no try-block wrap, no commit frame): a standalone FlushOutgoingMessages
    //    postprocessor is the only flush trigger and must stay.
    //
    // Exactly one of these runs, and at most one of them flushes.
    //
    // GH-4742: in the three flushing shapes above, the flush is emitted as its own FlushOutboxAfterCommit
    // frame right after the frame that commits, rather than as that frame's last statement. The generated
    // sequence is byte-for-byte the same work in the same order; what changes is that a postprocessor
    // inserted between the two now actually lands between them, which is what [DeduplicatedWithResponse]
    // needs. FlushOutboxAfterCommit carries the IFlushesMessages marker those frames used to carry, so
    // HttpChain.requiresFlush() still sees a flush and still does not append a standalone (pre-commit)
    // FlushOutgoingMessages.
    private static void applyEagerCommitOrLightweightFlush(IChain chain, TransactionMiddlewareMode mode,
        bool enrolledInTransaction, bool multiTenantTransaction, Type dbContextType,
        bool tenantedLightweight, bool lightweightEnlisted, Frame saveChanges)
    {
        if (enrolledInTransaction)
        {
            if (mode == TransactionMiddlewareMode.Lightweight)
            {
                scrapeDomainEventsBeforeSaving(chain, dbContextType, saveChanges);
            }

            chain.Postprocessors.Add(new CommitEfCoreEnvelopeTransaction());
            chain.Postprocessors.Add(new FlushOutboxAfterCommit());
        }
        else if (multiTenantTransaction)
        {
            chain.Postprocessors.Add(new CommitTenantedDbContextTransaction(dbContextType));
            chain.Postprocessors.Add(new FlushOutboxAfterCommit());
        }
        else if (tenantedLightweight)
        {
            // GH-4611: BuildAndEnrollAsync enlisted the MessageContext in the outbox, so cascades are
            // buffered rather than sent immediately. There is no explicit transaction to commit in
            // Lightweight mode, but the buffer still has to be flushed AFTER the SaveChangesAsync
            // postprocessor -- and, for an HTTP endpoint, before the response writer, which is why the
            // flush frame is IFlushesMessages rather than a plain FlushOutgoingMessages.
            //
            // GH-4630: a message handler's pipeline does its own flush, so that chain gets the scrape
            // and the commit without one. Neither shape ran the domain event scrapers before.
            scrapeDomainEventsBeforeSaving(chain, dbContextType, saveChanges);
            chain.Postprocessors.Add(new CommitTransactionOpenedByTheOutbox(dbContextType));
            if (chain.ShouldFlushOutgoingMessages())
            {
                chain.Postprocessors.Add(new FlushOutboxAfterCommit());
            }
        }
        else if (lightweightEnlisted)
        {
            // GH-4630. No flush here: Executor/TracingExecutor call FlushOutgoingMessagesAsync() once
            // the handler returns, and adding a second trigger would either double-send or trip the
            // MultiFlushMode.OnlyOnce warning.
            scrapeDomainEventsBeforeSaving(chain, dbContextType, saveChanges);
            chain.Postprocessors.Add(new CommitTransactionOpenedByTheOutbox(dbContextType));
        }
        else if (mode != TransactionMiddlewareMode.Eager
                 && chain.RequiresOutbox() && chain.ShouldFlushOutgoingMessages())
        {
#pragma warning disable CS4014
            chain.Postprocessors.Add(new FlushOutgoingMessages());
#pragma warning restore CS4014
        }
    }

    // GH-5262. See ScrapeDomainEvents: the scrape has to land in the middleware's own save, not in a second
    // one after the entity changes have already committed.
    private static void scrapeDomainEventsBeforeSaving(IChain chain, Type dbContextType, Frame saveChanges)
    {
        chain.Postprocessors.Insert(chain.Postprocessors.IndexOf(saveChanges), new ScrapeDomainEvents(dbContextType));
    }

    /// <summary>
    ///     GH-4630. <see cref="TransactionMiddlewareMode.Eager" /> emits an explicit
    ///     <c>BeginTransactionAsync()</c>, and EF Core's retrying execution strategy refuses
    ///     user-initiated transactions outright. Left alone that is a runtime failure on the first
    ///     message through every handler that touches this DbContext, with an EF Core exception that
    ///     says nothing about Wolverine. Fail while the chain is being built instead, and name the way
    ///     out.
    /// </summary>
    private void assertNoRetryingExecutionStrategy(IChain chain, IServiceContainer container, Type dbContextType)
    {
        if (!_retryingExecutionStrategies.TryFind(dbContextType, out var retries))
        {
            retries = detectsRetryingExecutionStrategy(container, dbContextType);
            _retryingExecutionStrategies = _retryingExecutionStrategies.AddOrUpdate(dbContextType, retries);
        }

        if (!retries) return;

        // GH-4629 + GH-4630. Both diagnostics land here, and they must NOT offer the same remedy. A
        // chain that is merely configured for Eager can genuinely move to Lightweight. A chain that
        // FORCED Eager -- it returns an EfCoreOp writing outside SaveChangesAsync, or carries
        // [RequiresEagerTransaction] -- cannot: ResolveEffectiveMode returns Eager for it ahead of
        // every tag, attribute and default, so telling that user to switch modes sends them round a
        // loop back to this same exception.
        if (EfCoreOpFrames.RequiresEagerTransaction(chain))
        {
            throw new InvalidOperationException(
                $"{chain.Description} needs the eager transaction because it writes outside SaveChangesAsync -- it returns an {nameof(EfCoreOp)}, or is marked [{nameof(RequiresEagerTransactionAttribute)}] -- but {dbContextType.FullNameInCode()} is registered with EnableRetryOnFailure(), and EF Core's retrying execution strategy refuses the user-initiated transaction that needs. " +
                $"Switching to {nameof(TransactionMiddlewareMode)}.{nameof(TransactionMiddlewareMode.Lightweight)} will NOT help here, because the operation forces {nameof(TransactionMiddlewareMode.Eager)} whatever the configuration says. " +
                $"Either drop EnableRetryOnFailure() from the DbContext registration, or do the work through the DbContext yourself inside an explicit execution strategy instead of returning an {nameof(EfCoreOp)}.");
        }

        throw new InvalidOperationException(
            $"{chain.Description} uses the EF Core transactional middleware in {nameof(TransactionMiddlewareMode)}.{nameof(TransactionMiddlewareMode.Eager)} mode, but {dbContextType.FullNameInCode()} is registered with EnableRetryOnFailure(). " +
            $"EF Core's retrying execution strategy does not allow the explicit BeginTransactionAsync() that Eager mode emits, so this chain would throw on every message. " +
            $"Either switch to {nameof(TransactionMiddlewareMode)}.{nameof(TransactionMiddlewareMode.Lightweight)} -- UseEntityFrameworkCoreTransactions(TransactionMiddlewareMode.Lightweight) for the whole application, or [Transactional(Mode = TransactionMiddlewareMode.Lightweight)] on just this handler -- or drop EnableRetryOnFailure() from the DbContext registration.");
    }

    private static bool detectsRetryingExecutionStrategy(IServiceContainer container, Type dbContextType)
    {
        try
        {
            using var nested = container.Services.CreateScope();
            var dbContext = resolveDbContext(nested, dbContextType);
            return dbContext.Database.CreateExecutionStrategy().RetriesOnFailure;
        }
        catch (Exception)
        {
            // The DbContext cannot be built here at all (an opaque registration, a tenant builder with
            // no tenants yet, an in-memory provider). This check is a courtesy that turns a runtime
            // failure into a startup one; it is not itself a gate, so a DbContext we cannot inspect is
            // left alone exactly as before.
            return false;
        }
    }

    /// <summary>
    /// Resolves the effective transaction mode for a chain by checking (in order):
    /// 0. Whether anything in the chain writes OUTSIDE SaveChangesAsync, which forces Eager
    /// 1. The chain tag (set when TransactionalAttribute.Modify has already run)
    /// 2. The [Transactional] attribute directly on handler methods/types (for when
    ///    side effects are processed by SideEffectPolicy before the attribute's Modify runs)
    /// 3. The configured DefaultMode
    /// </summary>
    internal TransactionMiddlewareMode ResolveEffectiveMode(IChain chain)
    {
        // GH-4629. A set-based operation is its own statement: in Lightweight mode there is no
        // transaction around it, so it commits whether or not the SaveChangesAsync carrying the
        // outbox ever does. That is not a preference to be overridden by configuration, an
        // attribute or a policy -- it is the chain saying it needs a transaction. Checked ahead of
        // everything else for exactly that reason.
        if (EfCoreOpFrames.RequiresEagerTransaction(chain))
        {
            return TransactionMiddlewareMode.Eager;
        }

        // Check the tag first (set by TransactionalAttribute.Modify when it has already run)
        if (chain.Tags.TryGetValue(TransactionModeKey, out var modeObj))
        {
            return (TransactionMiddlewareMode)modeObj;
        }

        // Check handler method and type attributes directly for when SideEffectPolicy
        // processes Storage return types before TransactionalAttribute.Modify has run
        foreach (var call in chain.HandlerCalls())
        {
            var methodAttr = call.Method.GetCustomAttribute<TransactionalAttribute>();
            if (methodAttr is { IsModeExplicitlySet: true })
            {
                // Cache it in the tag for subsequent calls
                chain.Tags[TransactionModeKey] = methodAttr.Mode;
                return methodAttr.Mode;
            }

            var typeAttr = call.HandlerType.GetCustomAttribute<TransactionalAttribute>();
            if (typeAttr is { IsModeExplicitlySet: true })
            {
                chain.Tags[TransactionModeKey] = typeAttr.Mode;
                return typeAttr.Mode;
            }
        }

        return DefaultMode;
    }

    private Frame createTenantedDbContext(IChain chain, IServiceContainer container, Type dbContextType)
    {
        var frame = typeof(CreateTenantedDbContext<>).CloseAndBuildAs<MethodCall>(dbContextType);

        // The tenant builder owns the context. Resolving an abstraction from DI and casting it back
        // would create a second context (the migrations/default-tenant registration), as well as a
        // duplicate local variable. Expose the built context under every matching abstraction so
        // code-generated handler dependencies use the same unit of work as the middleware.
        foreach (var abstraction in chain.ServiceDependencies(container, Type.EmptyTypes)
                     .Where(x => _abstractions.TryFind(x, out var concrete) && concrete == dbContextType)
                     .Distinct())
        {
            new DbContextAbstractionVariable(frame.ReturnVariable!, abstraction);
        }

        return frame;
    }

    // Follow the parent variable if code generation renames it (e.g. a DbContext named Context).
    // The alias creates no declaration or disposal scope of its own.
    private class DbContextAbstractionVariable : CastVariable
    {
        public DbContextAbstractionVariable(Variable context, Type abstractionType) : base(context, abstractionType)
        {
            Creator = context.Creator;
        }

        public override string Usage => $"(({VariableType.FullNameInCode()}){Inner.Usage})";
    }

    private bool isMultiTenanted(IServiceContainer container, Type dbContextType)
    {
        return container.HasRegistrationFor(typeof(IDbContextBuilder<>).MakeGenericType(dbContextType));
    }

    // EnlistDbContextInOutbox generates a runtime EfCoreEnvelopeTransaction, whose constructor throws
    // unless the application has database-backed message persistence (see
    // MessageContextExtensions.TryFindMessageDatabase - this mirrors its outer type check). Without a
    // message database there is no outbox to protect, so leave the chain on its pre-existing send-now
    // composition rather than generate code that fails on every request.
    private static bool hasDatabaseBackedMessagePersistence(IServiceContainer container)
    {
        var runtime = container.Services.GetRequiredService<IWolverineRuntime>();
        return runtime.Storage is IMessageDatabase or MultiTenantedMessageStore;
    }

    // HttpChain is the only chain type whose Scoping is HttpEndpoints. Detected via the scoping enum
    // rather than a type reference so Wolverine.EntityFrameworkCore need not depend on Wolverine.Http.
    private static bool isHttpChain(IChain chain)
    {
        return chain.Scoping == MiddlewareScoping.HttpEndpoints;
    }

    public void ApplyTransactionSupport(IChain chain, IServiceContainer container, Type entityType)
    {
        // GH-3039: For a saga whose OWN state is persisted by EF Core, defer to the saga's transaction-
        // support application at codegen time (SagaChain.DetermineFrames -> the no-entity
        // ApplyTransactionSupport below). That runs AFTER every IHandlerPolicy, so a transaction mode set
        // on the chain by a user policy (chain.Tags["TransactionMiddlewareMode"]) is honored. This entity
        // overload is otherwise invoked by SideEffectPolicy when a handler returns a storage action
        // (Insert<T>/Update<T>/UnitOfWork<T>/...), which happens DURING policy application - before a
        // marker-interface IHandlerPolicy has had a chance to set the mode tag. Applying it here would
        // lock in DefaultMode and the UsingEfCoreTransaction idempotency guard would then block the later,
        // correctly-moded application - silently dropping the eager transaction for storage-action saga
        // handlers.
        //
        // GH-3342: but ONLY defer when EF Core actually persists the saga. When the saga's state lives in
        // another store (e.g. the SqlServer message store) and it merely RETURNS an EF Core storage
        // action, SagaChain.DetermineFrames applies THAT other provider's transaction support, never EF
        // Core's - so this is the only place EF Core's SaveChanges/transaction for the storage action
        // gets applied. Skipping it there dropped the entity write entirely, and a later [Entity] load of
        // that entity came back null (a Required=false handler NRE'd on it; a Required handler was
        // silently skipped). Fall through and apply EF Core's transaction support in that case.
        if (chain is SagaChain saga && TryDetermineDbContextType(saga.SagaType, container) != null) return;

        if (chain.Tags.ContainsKey(UsingEfCoreTransaction)) return;
        chain.Tags.Add(UsingEfCoreTransaction, true);

        var dbType = DetermineDbContextType(entityType, container);

        var mode = ResolveEffectiveMode(chain);

        var enrolledInTransaction = false;
        var multiTenantTransaction = false;
        var tenantedLightweight = false;
        var lightweightEnlisted = false;
        if (mode == TransactionMiddlewareMode.Eager)
        {
            assertNoRetryingExecutionStrategy(chain, container, dbType);

            if (isMultiTenanted(container, dbType))
            {
                var createContext = createTenantedDbContext(chain, container, dbType);
                chain.Middleware.Insert(0, createContext);
                chain.Middleware.Insert(0, new StartDatabaseTransactionForDbContext(dbType, chain.Idempotency, ResolveIsolationLevel(chain)));
                multiTenantTransaction = true;
            }
            else
            {
                chain.Middleware.Insert(0, new EnrollDbContextInTransaction(dbType, chain.Idempotency, ResolveIsolationLevel(chain)));
                enrolledInTransaction = true;
            }
        }
        else if (isMultiTenanted(container, dbType))
        {
            // GH-4611, the storage-action counterpart of the branch in the no-entity overload above. See
            // there for why Lightweight mode has to build the DbContext through the tenant builder too.
            chain.Middleware.Insert(0, createTenantedDbContext(chain, container, dbType));
            tenantedLightweight = true;
        }
        else if (isHttpChain(chain) && hasDatabaseBackedMessagePersistence(container))
        {
            // GH-3353, the storage-action counterpart to the GH-3291 branch in the no-entity overload
            // above: a Wolverine.Http endpoint has no incoming envelope, so its MessageContext.Transaction
            // stays null in Lightweight mode and cascaded messages are dispatched by the send-now branch
            // of MessageBus.PersistOrSendAsync BEFORE the SaveChangesAsync postprocessor commits.
            //
            // Unlike that branch, do NOT gate on chain.RequiresOutbox(). This overload runs from
            // SideEffectPolicy, which the WolverineOptions constructor registers ahead of
            // OutgoingMessagesPolicy, and HttpChain.RequiresOutbox() only reflects an injected
            // IMessageBus/MessageContext - an endpoint that cascades purely through its return tuple
            // (the very shape that returns a storage action instead of injecting the DbContext) can
            // never satisfy it here. Enlisting when the endpoint turns out not to cascade anything is a
            // no-op flush at commit time.
            chain.Middleware.Insert(0, new EnlistDbContextInOutbox(dbType));
            enrolledInTransaction = true;
        }
        else if (!isHttpChain(chain) && chain.RequiresOutbox() && hasDatabaseBackedMessagePersistence(container))
        {
            // GH-4630, the storage-action counterpart of the message-handler branch in the no-entity
            // overload above. See there for why a Lightweight message handler's cascades need the
            // DbContext enlisted even though its MessageContext already buffers them.
            chain.Middleware.Insert(0, new EnlistDbContextInOutbox(dbType, chain.Idempotency));
            lightweightEnlisted = true;
        }

        var abstractionType = chain.ServiceDependencies(container, Type.EmptyTypes).FirstOrDefault(x => _abstractions.Contains(x));
        if (abstractionType != null && !isMultiTenanted(container, dbType))
        {
            chain.Middleware.Insert(0, new CastDbContextFrame(abstractionType, dbType));
        }

        applyAncillaryStoreFirst(chain, container, dbType);

        var saveChangesAsync =
            dbType.GetMethod(nameof(DbContext.SaveChangesAsync), [typeof(CancellationToken)]);

        var call = new SaveChangesCall(dbType, saveChangesAsync!)
        {
            CommentText = "Added by EF Core Transaction Middleware"
        };

        chain.Postprocessors.Add(call);

        // See applyEagerCommitOrLightweightFlush + the no-entity overload above (GH-2917).
        applyEagerCommitOrLightweightFlush(chain, mode, enrolledInTransaction, multiTenantTransaction, dbType,
            tenantedLightweight, lightweightEnlisted, call);
    }

    /// <inheritdoc />
    /// <remarks>
    ///     GH-5108. Only for the shape where the DbContext's own transaction provably reaches the deduplication
    ///     table: <see cref="TransactionMiddlewareMode.Eager" /> with a single, non-tenanted DbContext
    ///     (<see cref="EnrollDbContextInTransaction" /> begins the transaction and
    ///     <see cref="CommitEfCoreEnvelopeTransaction" /> commits it), against one relational message database.
    ///     That is the same assumption the EF Core outbox already makes when it writes Wolverine's envelope
    ///     rows through the DbContext's connection.
    ///     <para>
    ///     Everything else keeps claim-and-release: Lightweight mode has no transaction to ride, a
    ///     database-per-tenant DbContext or message store commits somewhere other than the main store, and a
    ///     saga's EF Core transaction is applied after deduplication is woven.
    ///     </para>
    /// </remarks>
    public bool TryBuildTransactionalDeduplication(IChain chain, Variable deduplicationId,
        DeduplicationRequirement requirement, IServiceContainer container,
        [NotNullWhen(true)] out TransactionalDeduplication? deduplication)
    {
        deduplication = null;

        if (!chain.Middleware.OfType<EnrollDbContextInTransaction>().Any()) return false;
        if (!chain.Postprocessors.OfType<CommitEfCoreEnvelopeTransaction>().Any()) return false;

        var runtime = container.Services.GetRequiredService<IWolverineRuntime>();
        var dbContextType = DetermineDbContextType(chain, container);
        var store = runtime.Stores.HasAncillaryStoreFor(dbContextType)
            ? runtime.Stores.FindAncillaryStore(dbContextType)
            : runtime.Storage;

        if (store is not IMessageDatabase { Deduplication: ITransactionalDeduplicationStore }) return false;

        var claim = new ClaimDeduplicationIdInEfCoreTransactionFrame(deduplicationId, requirement.Window);

        deduplication = new TransactionalDeduplication
        {
            Check = claim,
            IsDuplicate = claim.Variable,
            Claim = new EfCoreDeduplicationClaimHeldFrame(claim.Variable, deduplicationId,
                chain.BuildDeduplicationOutcomeFrame(DeduplicatedExecutionOutcome.Claimed))
        };

        return true;
    }

    public bool CanApply(IChain chain, IServiceContainer container)
    {
        if (chain is SagaChain saga)
        {
            var sagaType = saga.SagaType;
            return TryDetermineDbContextType(sagaType, container) != null;
        }

        // GH-4712. The same detection Marten added for GH-2941, for the same two reasons. Chain
        // .ServiceDependencies only walks Middleware.OfType<MethodCall>(), and every load frame in the
        // [Entity] family resolves its DbContext through IMethodVariables.FindVariable at codegen time
        // instead -- a local in the generated method, never a chain dependency -- so the policy and the
        // frames look at two different things that never meet. AND on a message handler the attributes'
        // Modify() does not run until HandlerChain.applyCustomizations, long after AutoApplyTransactions
        // has already decided, so the frames do not exist to be found either.
        //
        // Without this, a handler that loads an entity declaratively and mutates it emits no
        // SaveChangesAsync at all, with AutoApplyTransactions() or with an explicit [Transactional]
        // -- which also falls through to InMemoryPersistenceFrameProvider and does nothing. EF Core is
        // where that loses data rather than merely doing nothing, because its change tracker makes an
        // in-place mutation look like it should persist.
        var serviceDependencies = chain.ServiceDependencies(container, Type.EmptyTypes).ToArray();
        return serviceDependencies.Any(x => x.CanBeCastTo<DbContext>() || _abstractions.Contains(x));
    }

    /// <summary>
    /// GH-4712. The DbContext types implied by this chain's load attributes, and since GH-6366 by any query plan
    /// a step method returns, which are invisible to <c>ServiceDependencies</c>. Deliberately keyed off the
    /// ATTRIBUTES and the step signatures rather than the frames they lead to, so it works on both orderings --
    /// HTTP matches parameters during chain construction, message handlers not until codegen, long after this
    /// is asked.
    ///
    /// Must read the same set that <see cref="DeclarativeLoadDependencies.ProvidersClaiming" /> uses
    /// to claim the chain, or a claimed chain cannot name its context.
    /// </summary>
    internal IEnumerable<Type> DbContextTypesFromLoadAttributes(IChain chain, IServiceContainer container)
    {
        foreach (var entityType in chain.DeclarativelyLoadedEntityTypes(this, container))
        {
            // Resolving the entity's own DbContext is what keeps this from claiming a Marten or Polecat
            // [Entity] chain in an application that registers more than one kind of store.
            var dbContextType = TryDetermineDbContextType(entityType, container);
            if (dbContextType != null)
            {
                yield return dbContextType;
            }
        }
    }

    /// <summary>
    /// GH-4631. EF Core is designated by a <c>DbContext</c> type or a registered DbContext abstraction —
    /// the same two spellings <see cref="DetermineDbContextType(IChain,IServiceContainer)" /> already
    /// resolves when a chain depends on more than one DbContext.
    /// </summary>
    public bool OwnsStorageType(Type storageType, IServiceContainer container)
    {
        return storageType.CanBeCastTo<DbContext>() || _abstractions.Contains(storageType);
    }

    /// <summary>
    /// EF Core is the one provider whose transaction owner is a plain service dependency, so it is the one
    /// provider that can tell Wolverine which enrolled store a handler's durable inbox row belongs in
    /// (GH-3870). Deliberately the same <see cref="DetermineDbContextType(IChain,IServiceContainer)" /> the
    /// transactional middleware uses, so the inbox row and the SaveChanges land in the same database.
    /// </summary>
    public Type? TryDetermineTransactionOwnerType(IChain chain, IServiceContainer container)
    {
        if (!CanApply(chain, container) && !DbContextTypesFromLoadAttributes(chain, container).Any()) return null;

        try
        {
            return DetermineDbContextType(chain, container);
        }
        catch (Exception)
        {
            // Ambiguous or unresolvable - DetermineDbContextType throws a chain-specific message that
            // codegen surfaces to the developer. This runs at startup while building the inbox routing
            // map, where the safe answer is "no ancillary store", exactly as before GH-3870.
            return null;
        }
    }

    internal Type? TryDetermineDbContextType(Type entityType, IServiceContainer container)
    {
        if (_dbContextTypes.TryFind(entityType, out var dbContextType))
        {
            return dbContextType;
        }

        using var nested = container.Services.CreateScope();

        // Need to check for multi-tenanted candidates FIRST
        var multiTenantCandidates = container.FindMatchingServices(type => type.Closes(typeof(IDbContextBuilder<>)))
            .Select(x => x.ServiceType).ToArray();

        foreach (var candidate in multiTenantCandidates)
        {
            var builder = (IDbContextBuilder)nested.ServiceProvider.GetRequiredService(candidate);
            var dbContext = builder.BuildForMain();
            
            try
            {
                if (dbContext.Model.FindEntityType(entityType) != null)
                {
                    _dbContextTypes = _dbContextTypes.AddOrUpdate(entityType, builder.DbContextType);
                    return builder.DbContextType;
                }
            }
            catch (InvalidOperationException e)
            {
                var logger = container.Services.GetService<ILogger<EFCorePersistenceFrameProvider>>();
                logger?.LogError(e, "Error trying to use DbContext type {DbContextType}", candidate.FullNameInCode());
            }
        }
        
        var candidates = container.FindMatchingServices(type => type.CanBeCastTo<DbContext>())
            .Select(x => x.ServiceType).ToArray();

        foreach (var candidate in candidates)
        {
            var dbContext = (DbContext)nested.ServiceProvider.GetService(candidate)!;
            try
            {
                if (dbContext!.Model.FindEntityType(entityType) != null)
                {
                    _dbContextTypes = _dbContextTypes.AddOrUpdate(entityType, candidate);
                    return candidate;
                }
            }
            catch (InvalidOperationException e)
            {
                var logger = container.Services.GetService<ILogger<EFCorePersistenceFrameProvider>>();
                logger?.LogError(e, "Error trying to use DbContext type {DbContextType}", candidate.FullNameInCode());
            }
        }

        _dbContextTypes = _dbContextTypes.AddOrUpdate(entityType, null);
        return null;
    }
    
    internal Type DetermineDbContextType(Type entityType, IServiceContainer container)
    {
        var contextType = TryDetermineDbContextType(entityType, container);
        if (contextType == null)
        {
            throw new ArgumentOutOfRangeException("Unable to determine a DbContext type that persists " +
                                                  entityType.FullNameInCode());
        }

        return contextType;
    }

    public Type DetermineDbContextType(IChain chain, IServiceContainer container)
    {
        if (chain is SagaChain saga)
        {
            return DetermineDbContextType(saga.SagaType, container);
        }

        IEnumerable<Type> FindDbContextTypes()
        {
            var dependencies = chain.ServiceDependencies(container, Type.EmptyTypes);

            var contextTypes = dependencies.Where(x => x.CanBeCastTo<DbContext>()).ToArray();
            var abstractionTypes = dependencies.Where(x => _abstractions.Contains(x)).ToArray();

            return contextTypes
                .Concat(abstractionTypes.Select(x => _abstractions.TryFind(x, out var concrete) ? concrete : null))
                // GH-4712. A declaratively loaded entity uses its DbContext just as much as a parameter
                // does, and CanApply now says so -- this has to agree, or a chain it claims cannot name a
                // context and the bootstrap fails. Two attributes implying two different contexts lands in
                // the existing "multiple DbContext types detected" error, which already tells the developer
                // how to designate one.
                .Concat(DbContextTypesFromLoadAttributes(chain, container))
                .OfType<Type>() // Removes nullability
                .Distinct()
                .ToArray();
        }

        var contextTypes = FindDbContextTypes().ToArray();

        // Explicit, no-magic disambiguation. When a chain depends on more than one DbContext-shaped
        // service, the developer designates the transactional one with either [Transactional(typeof(X))]
        // (carried as a chain tag) or [Storage(typeof(X))] (carried as chain.AncillaryStoreType). X may
        // be a concrete DbContext or a registered DbContext abstraction. A designation that names a type
        // the chain does not actually depend on fails loudly rather than silently picking a default.
        var designated = resolveDesignatedDbContext(chain, contextTypes);
        if (designated != null)
        {
            return designated;
        }

        if (contextTypes.Length == 0)
        {
            var sagaType = chain.HandlerCalls().SelectMany(x => x.Creates)
                .Where(x => x.VariableType.CanBeCastTo<Saga>())
                .Select(x => x.VariableType)
                .FirstOrDefault();

            if (sagaType != null)
            {
                return DetermineDbContextType(sagaType, container);
            }

            throw new InvalidOperationException(
                $"Cannot determine the {nameof(DbContext)} type for {chain.Description}");
        }

        if (contextTypes.Length > 1)
        {
            throw new InvalidOperationException(
                $"Cannot determine the {nameof(DbContext)} type for {chain.Description}, multiple {nameof(DbContext)} types detected: {contextTypes.Select(x => x.Name).Join(", ")}. " +
                $"Wolverine will not guess which one owns the transaction. Either remove the automatic transactional middleware from this handler (e.g. with [NonTransactional] or by not calling AutoApplyTransactions), " +
                $"or explicitly designate the transactional {nameof(DbContext)} with [Transactional(typeof(YourDbContext))] or [Storage(typeof(YourDbContext))] on the handler.");
        }

        return contextTypes.Single();
    }

    /// <summary>
    /// Resolve an explicit transactional-DbContext designation for this chain, or null when there is
    /// none. Two equivalent, EF-Core-agnostic markers are honored:
    /// <list type="bullet">
    /// <item><c>[Transactional(typeof(X))]</c> — carried as the <see cref="TransactionalAttribute.TransactionalDbContextTypeKey"/> chain tag.</item>
    /// <item><c>[Storage(typeof(X))]</c> — carried as <see cref="IChain.AncillaryStoreType"/>.</item>
    /// </list>
    /// X may be a concrete DbContext or a registered DbContext abstraction. A designation that names a
    /// type the chain does not depend on throws; a <see cref="IChain.AncillaryStoreType"/> that names a
    /// non-DbContext ancillary store (a genuine Marten/Polecat secondary store) is ignored here.
    /// </summary>
    private Type? resolveDesignatedDbContext(IChain chain, Type[] contextTypes)
    {
        // The tag is only set at codegen on a message handler, after inbox routing has asked
        var transactionalType = chain.Tags.TryGetValue(TransactionalAttribute.TransactionalDbContextTypeKey, out var tagged)
            && tagged is Type taggedType
                ? taggedType
                : findTransactionalAttributeType(chain);

        if (transactionalType != null)
        {
            return validateDesignation(transactionalType, chain, contextTypes, "[Transactional]");
        }

        // [Storage(typeof(X))] designation. We read the attribute directly off the handler rather than
        // relying on chain.AncillaryStoreType, because DetermineDbContextType runs from
        // AutoApplyTransactions before the StorageAttribute's eager policy / Modify has populated
        // AncillaryStoreType. Only honored when X resolves to one of this chain's DbContext candidates;
        // a [Storage] that names a genuine Marten/Polecat ancillary store on some other chain is ignored
        // here and left to that integration.
        var storageType = findStorageAttributeType(chain) ?? chain.AncillaryStoreType;
        if (storageType != null)
        {
            var resolved = _abstractions.TryFind(storageType, out var concrete) ? concrete : storageType;

            // If it names a DbContext-shaped type (or registered abstraction) but isn't actually a
            // dependency, fail loudly the same way the [Transactional] tag does — a typo shouldn't
            // silently fall through to the ambiguity error.
            if (resolved.CanBeCastTo<DbContext>() || _abstractions.Contains(storageType))
            {
                return validateDesignation(storageType, chain, contextTypes, "[Storage]");
            }
        }

        return null;
    }

    private static Type? findTransactionalAttributeType(IChain chain)
    {
        foreach (var call in chain.HandlerCalls())
        {
            var att = call.Method.GetCustomAttribute<TransactionalAttribute>(inherit: true)
                      ?? call.HandlerType.GetCustomAttribute<TransactionalAttribute>(inherit: true);

            if (att?.DbContextType != null)
            {
                return att.DbContextType;
            }
        }

        // Only message handlers apply attributes from their input type
        return chain is HandlerChain
            ? chain.InputType()?.GetCustomAttribute<TransactionalAttribute>(inherit: true)?.DbContextType
            : null;
    }

    private static Type? findStorageAttributeType(IChain chain)
    {
        foreach (var call in chain.HandlerCalls())
        {
            var att = call.Method.GetCustomAttribute<StorageAttribute>(inherit: true)
                      ?? call.HandlerType.GetCustomAttribute<StorageAttribute>(inherit: true);

            if (att != null)
            {
                return att.StoreType;
            }
        }

        return null;
    }

    private Type validateDesignation(Type designated, IChain chain, Type[] contextTypes, string source)
    {
        var resolved = _abstractions.TryFind(designated, out var concrete) ? concrete : designated;

        if (!contextTypes.Contains(resolved))
        {
            throw new InvalidOperationException(
                $"The {source} DbContextType {designated.FullNameInCode()} on {chain.Description} is not one of this chain's dependencies (directly or via a registered DbContext abstraction). " +
                $"Detected {nameof(DbContext)} types: {(contextTypes.Length == 0 ? "none" : contextTypes.Select(x => x.Name).Join(", "))}");
        }

        return resolved;
    }

    public class CastDbContextFrame : SyncFrame
    {
        private readonly Type _abstractionType;
        private readonly Type _dbContextType;
        private Variable _abstraction = null!;

        public CastDbContextFrame(Type abstractionType, Type dbContextType)
        {
            _abstractionType = abstractionType;
            _dbContextType = dbContextType;
            DbContext = new Variable(_dbContextType, concreteVariableName(abstractionType, dbContextType), this);
        }

        /// <summary>
        /// GH-4479. This frame emits `if (abstraction is not TDbContext concrete)`, so the pattern variable
        /// shares a scope with the abstraction variable it is testing. Both names default to their type's,
        /// and the conventional IFoo/Foo pairing reduces to the SAME identifier -- IBillingDbContext and
        /// BillingDbContext are both "billingDbContext" -- which emitted
        /// `if (billingDbContext is not BillingDbContext billingDbContext)` and failed with CS0128. The
        /// feature was unusable for anyone naming their types the normal way; it only worked because every
        /// test fixture happened to pair unrelated names (IOrderRepository/OrdersDbContext).
        ///
        /// <para>Renamed only on an actual collision, so generated code for the non-colliding pairings stays
        /// byte-identical and nobody with committed pre-generated code has to regenerate it.</para>
        /// </summary>
        private static string concreteVariableName(Type abstractionType, Type dbContextType)
        {
            var name = Variable.DefaultArgName(dbContextType);

            return name == Variable.DefaultArgName(abstractionType) ? "concrete" + name.Capitalize() : name;
        }

        public Variable DbContext { get; }

        public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
        {
            writer.WriteLine($"if ({_abstraction.Usage} is not {_dbContextType.FullNameInCode()} {DbContext.Usage}) throw new System.Exception($\"DbContext abstraction - {_abstraction.Usage} must be implemented by {_dbContextType.FullNameInCode()}.\");");
            Next?.GenerateCode(method, writer);
        }

        /// <summary>GH-6893. An F# handler taking a DbContext abstraction registered with WithDbContextAbstraction</summary>
        public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
        {
            var dbContextType = _dbContextType.FSharpName();
            var message = $"DbContext abstraction - {_abstraction.Usage} must be implemented by {_dbContextType.FullNameInCode()}.";
            writer.WriteLine(
                $"let {DbContext.Usage} = match box {_abstraction.FSharpUsage} with | :? {dbContextType} as concrete -> concrete | _ -> raise (System.Exception({message.ToStringLiteral()}))");
            Next?.GenerateFSharpCode(method, writer);
        }

        public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
        {
            _abstraction = chain.FindVariable(_abstractionType);
            yield return _abstraction;
        }
    }

    public class IncrementSagaVersionIfNecessary : SyncFrame
    {
        private readonly Type _dbContextType;
        private readonly Variable _saga;
        private Variable? _context;

        public IncrementSagaVersionIfNecessary(Type dbContextType, Variable saga)
        {
            _dbContextType = dbContextType;
            _saga = saga;
        }

        public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
        {
            yield return _saga;

            _context = chain.FindVariable(_dbContextType);
            yield return _context;
        }

        public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
        {
            writer.WriteLine("");
            writer.WriteComment("If the saga state changed, then increment its version to support optimistic concurrency");
            writer.WriteLine($"if ({_context!.Usage}.Entry({_saga.Usage}).State == {typeof(EntityState).FullName}.Modified) {{ {_saga.Usage}.Version += 1; }}");

            Next?.GenerateCode(method, writer);
        }

        /// <summary>GH-6753. The F# form of <see cref="GenerateCode" /></summary>
        public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
        {
            writer.WriteLine("");
            writer.WriteComment("If the saga state changed, then increment its version to support optimistic concurrency");
            writer.WriteLine(
                $"if {_context!.FSharpUsage}.Entry<{_saga.VariableType.FSharpName()}>({_saga.FSharpUsage}).State = {typeof(EntityState).FullName}.Modified then {_saga.FSharpUsage}.Version <- {_saga.FSharpUsage}.Version + 1");

            Next?.GenerateFSharpCode(method, writer);
        }
    }

    public class WrapSagaConcurrencyException : SyncFrame
    {
        private readonly Variable _saga;
        private readonly Frame _frame;

        public WrapSagaConcurrencyException(Variable saga, Frame frame)
        {
            _saga = saga;
            _frame = frame;
        }

        public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
        {
            foreach (var variable in _frame.FindVariables(chain)) yield return variable;
        }

        public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
        {
            writer.Write("BLOCK:try");
            _frame.GenerateCode(method, writer);
            writer.FinishBlock();

            writer.Write($"BLOCK:catch ({typeof(DbUpdateConcurrencyException).FullNameInCode()} error)");
            writer.WriteComment("Only intercepts concurrency error on the saga itself");

            writer.Write($"BLOCK:if ({typeof(Enumerable).FullNameInCode()}.Any(error.Entries, e => e.Entity == {_saga.Usage}))");
            writer.WriteLine($"throw new {typeof(SagaConcurrencyException).FullNameInCode()}($\"Saga of type {_saga.VariableType.FullNameInCode()} and identity {SagaChain.SagaIdVariableName} cannot be updated because of optimistic concurrency violations\");");
            writer.FinishBlock();

            writer.WriteComment("Rethrow any other exception");
            writer.WriteLine("throw;");
            writer.FinishBlock();

            Next?.GenerateCode(method, writer);
        }

        /// <summary>
        ///     GH-6753. The F# form of <see cref="GenerateCode" />. An exception the guarded arm does not match is
        ///     rethrown by the try/with itself.
        /// </summary>
        public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
        {
            writer.Write("BLOCK:try");
            _frame.GenerateFSharpCode(method, writer);

            // The wrapped commit may end on a `let!`, which cannot be the last line of the try
            writer.Write("()");
            writer.FinishBlock();

            writer.Write("BLOCK:with");
            writer.WriteComment("Only intercepts concurrency error on the saga itself");
            writer.Write(
                $"BLOCK:| :? {typeof(DbUpdateConcurrencyException).FullNameInCode()} as error when {typeof(Enumerable).FullNameInCode()}.Any(error.Entries, fun e -> obj.ReferenceEquals(e.Entity, {_saga.FSharpUsage})) ->");
            // The C# names the saga id variable, which a chain starting the saga does not declare in F#
            writer.WriteLine(
                $"raise ({typeof(SagaConcurrencyException).FSharpName()}(\"Saga of type {_saga.VariableType.FSharpName()} cannot be updated because of optimistic concurrency violations\"))");
            writer.FinishBlock();
            writer.FinishBlock();

            Next?.GenerateFSharpCode(method, writer);
        }

    }
}
