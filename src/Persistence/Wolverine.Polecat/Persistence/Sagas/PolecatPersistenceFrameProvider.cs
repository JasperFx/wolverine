using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Polecat;
using JasperFx.Events;
using Polecat.Events;
using Wolverine.Configuration;
using Wolverine.Polecat.Codegen;
using Wolverine.Polecat.Requirements;
using Wolverine.Persistence;
using Wolverine.Persistence.DocumentStores;
using Wolverine.Persistence.Codegen;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;

namespace Wolverine.Polecat.Persistence.Sagas;

internal partial class PolecatPersistenceFrameProvider : IPersistenceFrameProvider, IActorPersistenceSupport, Wolverine.Persistence.DocumentStores.IDocumentStoreFrameProvider
{
    // Polecat can persist any document, so CanPersist claims every type. Yield to selective
    // providers (EF Core) for the entity types they actually map, regardless of the order the
    // integrations were registered in
    public bool IsCatchAll => true;

    // GH-5572: completed sagas can be retained
    public SagaRetentionSupport SagaRetentionSupportFor(Type sagaType, IServiceContainer container) => SagaRetentionSupport.Supported;

    // GH-5514: lets the store-agnostic [DocumentExists<T>] in Wolverine.Persistence.Requirements reach this store
    Wolverine.Persistence.DocumentStores.Codegen.DocumentSessionTypes Wolverine.Persistence.DocumentStores.IDocumentStoreFrameProvider.SessionTypes
        => PolecatIntegration.SessionTypes;

    public bool CanPersist(Type entityType, IServiceContainer container, out Type persistenceService)
    {
        persistenceService = typeof(IDocumentSession);
        return true;
    }

    public Type DetermineSagaIdType(Type sagaType, IServiceContainer container)
    {
        // GH-6552: the member Polecat maps as the identity -- [Identity], else Id -- rather than a property named Id
        // only, so a document keyed by [Identity] public string Code reports string, not the Guid default
        var idMember = identityMemberOf(sagaType);
        if (idMember == null) return typeof(Guid);

        var idType = idMember is PropertyInfo property ? property.PropertyType : ((FieldInfo)idMember).FieldType;

        // GH-3942: unwrap Nullable<T>, so the stores agree on an aggregate's id type.
        // For `public AlertId? Id { get; set; }` the member verbatim is Nullable<AlertId>, which
        // WriteModelAttribute.FindIdentity treats as non-primitive, so it skipped the IdentifiedBy<T> escape hatch and
        // went looking for a Nullable<AlertId> member on the message that exists nowhere.
        return Nullable.GetUnderlyingType(idType) ?? idType;
    }

    /// <summary>
    ///     GH-6552. The member Polecat maps as the identity of <paramref name="entityType" />: an <c>[Identity]</c>
    ///     member, else <c>Id</c>, by JasperFx's shared document identity convention.
    /// </summary>
    public MemberInfo? DetermineIdentityMember(Type entityType, IChain chain, IServiceContainer container)
        => identityMemberOf(entityType);

    private static MemberInfo? identityMemberOf(Type entityType)
        => JasperFx.DocumentIdentity.FindIdMember(entityType, _ => true);

    /// <inheritdoc />
    /// <remarks>
    ///     GH-4570, the Polecat half of GH-4505. Unlike Marten, Wolverine's message store here is a separate
    ///     <c>DbDataSource</c> against the same SQL Server database
    ///     (<c>SqlServerMessageStore</c> builds one from the connection string), so the claim cannot simply
    ///     be queued as a storage operation — it is enlisted as an <c>ITransactionParticipant</c>, which is
    ///     handed the live connection and transaction.
    ///     <para>
    ///     Database-per-tenant falls through to the claim-and-release path deliberately: that composition
    ///     builds the main message store from <c>PolecatIntegration.MainConnectionString</c>, which is a
    ///     different database from the tenant one the session commits to.
    ///     </para>
    /// </remarks>
    public bool TryBuildTransactionalDeduplication(IChain chain, Variable deduplicationId,
        DeduplicationRequirement requirement, IServiceContainer container,
        [NotNullWhen(true)] out TransactionalDeduplication? deduplication)
    {
        deduplication = null;

        // Not CanApply -- that answers "could this provider own the chain's transaction?", and a chain that
        // merely takes an IDocumentSession satisfies it without ever committing one. Riding a transaction
        // that is never committed writes no claim at all, so the endpoint silently loses deduplication
        // entirely: every replay runs. Ask for the commit frame itself, which is the thing the claim has to
        // ride. See the Marten twin and deduplication_without_a_commit_keeps_the_release.
        if (!chain.Middleware.OfType<CreateDocumentSessionFrame>().Any()) return false;
        if (chain.Postprocessors.OfType<DocumentSessionSaveChanges>().FirstOrDefault() is not { } commit) return false;

        // Conservative on a tenancy this cannot read: an unknown cardinality falls back to
        // claim-and-release, which is correct everywhere, rather than assuming the message store shares
        // the session's database.
        var tenancy = resolveDeduplicationStore(chain, container).Options.Tenancy;
        if (tenancy is null || tenancy.Cardinality != JasperFx.Descriptors.DatabaseCardinality.Single)
        {
            return false;
        }

        var marker = chain.DetermineAncillaryStoreType();
        var check = new PolecatDeduplicationClaimExistsFrame(deduplicationId, marker);

        deduplication = new TransactionalDeduplication
        {
            Check = check,
            IsDuplicate = check.Variable,
            Claim = new QueuePolecatDeduplicationClaimFrame(deduplicationId, check.Variable, marker,
                requirement.Window, chain.BuildDeduplicationOutcomeFrame(DeduplicatedExecutionOutcome.Claimed)),
            CommitRaceWrapper = new RefuseDuplicateClaimAtCommitFrame(
                PolecatDeduplicationFailures.Classifier,
                lost => chain.BuildDeduplicationStopCondition(lost, DeduplicationOutcome.Duplicate, requirement)),
            Commit = commit
        };

        return true;
    }

    /// <summary>
    /// The store this chain writes to, on the same terms as the Marten twin: a store type this integration
    /// does not own, or one not registered in this container, falls through to the default store.
    /// </summary>
    private static IDocumentStore resolveDeduplicationStore(IChain chain, IServiceContainer container)
    {
        if (chain.DetermineAncillaryStoreType() is { } storeType && storeType.CanBeCastTo<IDocumentStore>()
                                                                 && container.Services.GetService(storeType) is
                                                                     IDocumentStore ancillary)
        {
            return ancillary;
        }

        return container.GetInstance<IDocumentStore>();
    }

    public void ApplyTransactionSupport(IChain chain, IServiceContainer container)
    {
        if (!chain.Middleware.OfType<CreateDocumentSessionFrame>().Any())
        {
            chain.Middleware.Add(new CreateDocumentSessionFrame(chain));
        }

        if (chain is not SagaChain)
        {
            if (!chain.Postprocessors.OfType<DocumentSessionSaveChanges>().Any())
            {
                chain.Postprocessors.Add(new DocumentSessionSaveChanges());
            }

            if (!chain.Postprocessors.OfType<FlushOutgoingMessages>().Any())
            {
                chain.Postprocessors.Add(new FlushOutgoingMessages());
            }
        }
    }

    public void ApplyTransactionSupport(IChain chain, IServiceContainer container, Type entityType)
    {
        ApplyTransactionSupport(chain, container);
    }

    /// <summary>
    /// GH-4631. Polecat is designated by one of its own store or session interfaces, which is also what an
    /// ancillary store marker type (<c>AddPolecatStore&lt;IMyStore&gt;()</c>) derives from.
    /// </summary>
    public bool OwnsStorageType(Type storageType, IServiceContainer container)
    {
        return storageType.CanBeCastTo<IDocumentStore>() || storageType.CanBeCastTo<IQuerySession>();
    }

    public bool CanApply(IChain chain, IServiceContainer container)
    {
        if (chain is SagaChain)
        {
            // GH-6476: not every saga. An ancillary Polecat store registers this provider too, and in a host whose
            // main message store is relational an unrouted saga belongs to that store's lightweight saga storage
            return this.ClaimsSagaOf(chain, container);
        }

        if (chain.ReturnVariablesOfType<IPolecatOp>().Any()) return true;

        // GH-2941: detect parameter attributes whose Modify() injects a non-MethodCall frame
        // depending on IDocumentSession. See MartenPersistenceFrameProvider.CanApply for the full
        // explanation; Polecat mirrors the Marten path structurally. Pairs with the upstream
        // Polecat fix (polecat#161, shipped in Polecat 4.2.1): DocumentSessionBase.SaveChangesAsync
        // now also runs queued ITransactionParticipants when there are no document operations
        // outstanding, so the StoreIncomingEnvelopeParticipant added via Session.StoreIncoming(...)
        // for a scheduled cascade actually executes inside the chain's session transaction.
        if (ChainHasPolecatSessionAttributes(chain)) return true;

        var serviceDependencies = chain
            .ServiceDependencies(container, new[] { typeof(IDocumentSession), typeof(IQuerySession), typeof(IDocumentOperations), typeof(global::JasperFx.Events.IEventOperations), typeof(global::JasperFx.Events.IEventStoreOperations), typeof(global::Polecat.Events.IEventOperations), typeof(global::JasperFx.Events.Documents.IDocumentSessionOperations), typeof(global::JasperFx.Events.Documents.IDocumentWriteOperations), typeof(global::JasperFx.Events.Documents.IDocumentReadOperations) }).ToArray();
                // A handler that takes the event operations straight as a parameter -- the shared
        // JasperFx.Events.IEventOperations / IEventStoreOperations, or Polecat's own IEventOperations -- is
        // unambiguously using this store, but none of those types appeared here, so
        // AutoApplyTransactions skipped the chain and nothing was ever committed. Appending
        // through the parameter queued into the session's unit of work and then silently
        // vanished, with no exception.
        //
        // GH-3956: same hole on the DOCUMENT side. See MartenPersistenceFrameProvider.CanApply.
        // IDocumentReadOperations and IQuerySession are probed but not matched on their own -- a read-only
        // parameter is not evidence that the chain writes anything.
        if (serviceDependencies.Any(x => x == typeof(IDocumentSession) || x == typeof(IDocumentOperations)
                                         || x.Closes(typeof(IEventStream<>))
                                         || x == typeof(global::JasperFx.Events.IEventOperations)
                                         || x == typeof(global::JasperFx.Events.IEventStoreOperations)
                                         || x == typeof(global::Polecat.Events.IEventOperations)
                                         || x == typeof(global::JasperFx.Events.Documents.IDocumentSessionOperations)
                                         || x == typeof(global::JasperFx.Events.Documents.IDocumentWriteOperations)))
        {
            return true;
        }

        // GH-4907: the IQuerySession permutation of GH-2941, as fixed for Marten in #4910. A read-only
        // parameter is served by casting the outbox-enrolled IDocumentSession, so a chain that reads AND
        // sends messages queues its envelopes on a session nothing commits: a scheduled message is never
        // handled, and a durable local one only ever runs from memory. Reading alone still does not claim
        // the chain; reading plus sending does.
        return serviceDependencies.Any(x => x == typeof(IQuerySession)
                                            || x == typeof(global::JasperFx.Events.Documents.IDocumentReadOperations))
               && chain.CanSendMessages(container);
    }

    private static bool ChainHasPolecatSessionAttributes(IChain chain)
    {
        foreach (var call in chain.HandlerCalls())
        {
            foreach (var parameter in call.Method.GetParameters())
            {
                if (parameter.GetCustomAttributes().Any(a => a is ReadAggregateAttribute)) return true;
            }
        }

        foreach (var call in chain.HandlerCalls())
        {
            if (call.Method.GetCustomAttributes().Any(IsDocumentExistsAttribute)) return true;
            if (call.HandlerType.GetCustomAttributes(true).OfType<Attribute>().Any(IsDocumentExistsAttribute)) return true;
        }

        var messageType = chain.InputType();
        if (messageType != null && messageType.GetCustomAttributes(true).OfType<Attribute>().Any(IsDocumentExistsAttribute))
        {
            return true;
        }

        return false;
    }

    private static bool IsDocumentExistsAttribute(Attribute attribute)
    {
        // GH-5514: the store-agnostic core [DocumentExists<T>] / [DocumentDoesNotExist<T>] ...
        if (attribute is Wolverine.Persistence.DocumentStores.IDocumentExistenceAttribute) return true;

        // ... and this store's own obsolete copies, but never another store's, so a host integrating
        // several stores claims chains exactly as it did before
        var type = attribute.GetType();
        if (!type.IsGenericType) return false;
        var def = type.GetGenericTypeDefinition();
#pragma warning disable CS0618
        return def == typeof(DocumentExistsAttribute<>) || def == typeof(DocumentDoesNotExistAttribute<>);
#pragma warning restore CS0618
    }

    public bool TryBuildAllFrame(Type entityType, IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame,
        [NotNullWhen(true)] out Variable? result)
    {
        var all = new AllFrame(entityType);
        frame = all;
        result = all.Result;
        return true;
    }

    public bool TryBuildFirstOrDefaultFrame(Type entityType, IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame,
        [NotNullWhen(true)] out Variable? result)
    {
        var first = new FirstOrDefaultFrame(entityType);
        frame = first;
        result = first.Result;
        return true;
    }

    public bool TryBuildQueryableFrame(Type elementType, IServiceContainer container,
        [NotNullWhen(true)] out Frame? frame,
        [NotNullWhen(true)] out Variable? result)
    {
        var queryable = new QueryableFrame(elementType);
        frame = queryable;
        result = queryable.Result;
        return true;
    }

    public Frame DetermineLoadFrame(IServiceContainer container, Type sagaType, Variable sagaId)
    {
        return new LoadDocumentFrame(sagaType, sagaId);
    }

    // GH-6258. An event-sourced actor's stream version is always checked; a document actor needs IRevisioned, which
    // turns on Polecat's numeric revision check for the document
    public string? WhyActorIsNotSupported(Type actorType, IServiceContainer container)
    {
        if (actorType.CanBeCastTo<EventSourcedSaga>()) return null;

        return actorType.CanBeCastTo<JasperFx.IRevisioned>()
            ? null
            : $"Polecat stores it as a document, and only checks the version of a document that implements {typeof(JasperFx.IRevisioned).FullNameInCode()}. Add IRevisioned to the actor type so a stale copy of it cannot overwrite a newer one";
    }

    public Frame DetermineActorLoadFrame(IServiceContainer container, Type actorType, Variable actorId)
    {
        return new LoadDocumentFrame(actorType, actorId) { InMemoryActor = true };
    }

    // GH-6359. Load an actor document, with its revision, for a slot loading its actors at start. Without it a slot
    // left every registered Polecat actor to be loaded by its next message
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Actor types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<Saga?> LoadActorAsync(IWolverineRuntime runtime, Type actorType, object id, string? tenantId,
        CancellationToken token)
    {
        if (runtime.Services.GetService(typeof(IDocumentStore)) is not IDocumentStore store) return null;

        await using var session = tenantId == null ? store.QuerySession() : store.QuerySession(tenantId);
        var method = typeof(PolecatPersistenceFrameProvider)
            .GetMethod(nameof(loadActorAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(actorType);

        return await ((Task<Saga?>)method.Invoke(null, [session, id, token])!).ConfigureAwait(false);
    }

    private static async Task<Saga?> loadActorAsync<TActor>(IQuerySession session, object id, CancellationToken token)
        where TActor : notnull
    {
        return await session.LoadAsync<TActor>(id, token).ConfigureAwait(false) as Saga;
    }

    // GH-7060. Rebuild an aggregate from its stream's events alone, never from the stored snapshot, for the round-trip
    // check of an event-sourced actor
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Aggregate types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    public async Task<object?> AggregateStreamAsync(IWolverineRuntime runtime, Type aggregateType, object streamId,
        long version, string? tenantId, CancellationToken token)
    {
        if (runtime.Services.GetService(typeof(IDocumentStore)) is not IDocumentStore store)
        {
            throw new InvalidOperationException("There is no Polecat IDocumentStore registered in this application");
        }

        await using var session = tenantId == null ? store.QuerySession() : store.QuerySession(tenantId);
        var method = typeof(PolecatPersistenceFrameProvider)
            .GetMethod(nameof(aggregateStreamAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(aggregateType);

        return await ((Task<object?>)method.Invoke(null, [session, streamId, version, token])!).ConfigureAwait(false);
    }

    private static async Task<object?> aggregateStreamAsync<TAggregate>(IQuerySession session, object streamId,
        long version, CancellationToken token) where TAggregate : class
    {
        return streamId switch
        {
            Guid id => await session.Events.AggregateStreamAsync<TAggregate>(id, version, token: token).ConfigureAwait(false),
            string key => await session.Events.AggregateStreamAsync<TAggregate>(key, version, token: token).ConfigureAwait(false),
            _ => throw new ArgumentOutOfRangeException(nameof(streamId),
                $"A Polecat stream is identified by a Guid or a string, not by {streamId.GetType().FullNameInCode()}")
        };
    }

    public Frame DetermineInsertFrame(Variable saga, IServiceContainer container)
    {
        return new DocumentSessionOperationFrame(saga, nameof(IDocumentSession.Insert));
    }

    public Frame CommitUnitOfWorkFrame(Variable saga, IServiceContainer container)
    {
        return new DocumentSessionSaveChanges();
    }

    public Frame DetermineUpdateFrame(Variable saga, IServiceContainer container)
    {
        // GH-5658: the loaded revision + 1, captured by LoadDocumentFrame
        if (saga.VariableType.CanBeCastTo<IRevisioned>())
        {
            // GH-7110: the copy of an actor its slot holds may be of one another node has completed since
            return Wolverine.Actors.ActorTypes.IsActorType(saga.VariableType)
                ? new WriteActorRevisionFrame(saga, false)
                : new UpdateSagaRevisionFrame(saga);
        }

        return new DocumentSessionOperationFrame(saga, nameof(IDocumentSession.Update));
    }

    /// <inheritdoc />
    /// <remarks>
    ///     GH-6035. <see cref="DetermineUpdateFrame" /> answers for a saga Wolverine loaded itself, and for an
    ///     <see cref="JasperFx.IRevisioned" /> saga it writes <c>UpdateRevision(saga, expectedSagaRevision)</c>
    ///     against a local that only the saga load frame declares. An <c>Update&lt;T&gt;</c> return value has no
    ///     such load, so a revisioned document updated that way got generated code that did not compile. The
    ///     document itself carries the revision it was loaded at, and every document store honours
    ///     <c>UpdateRevision(entity, entity.Version + 1)</c> as "move to the next revision, or fail with
    ///     <see cref="JasperFx.ConcurrencyException" /> if someone else got there first", so that is the frame.
    /// </remarks>
    public Frame DetermineStorageUpdateFrame(Variable entity, IServiceContainer container)
    {
        if (entity.VariableType.CanBeCastTo<IRevisioned>())
        {
            return new UpdateEntityRevisionFrame(entity);
        }

        return new DocumentSessionOperationFrame(entity, nameof(IDocumentSession.Update));
    }

    public Frame DetermineDeleteFrame(Variable sagaId, Variable saga, IServiceContainer container)
    {
        // GH-7110: completing an actor from a stale copy is a conflict, as saving one is
        if (saga.VariableType.CanBeCastTo<IRevisioned>() && Wolverine.Actors.ActorTypes.IsActorType(saga.VariableType))
        {
            return new WriteActorRevisionFrame(saga, true);
        }

        return new DocumentSessionOperationFrame(saga, nameof(IDocumentSession.Delete));
    }

    public Frame DetermineStoreFrame(Variable saga, IServiceContainer container)
    {
        return new DocumentSessionOperationFrame(saga, nameof(IDocumentSession.Store));
    }

    public Frame DetermineDeleteFrame(Variable variable, IServiceContainer container)
    {
        return new DocumentSessionOperationFrame(variable, nameof(IDocumentSession.Delete));
    }

    public Frame DetermineStorageActionFrame(Type entityType, Variable action, IServiceContainer container)
    {
        var method = typeof(PolecatStorageActionApplier).GetMethod("ApplyAction")!
            .MakeGenericMethod(entityType);

        var call = new MethodCall(typeof(PolecatStorageActionApplier), method);
        call.Arguments[1] = action;

        return call;
    }

    public Frame[] DetermineFrameToNullOutMaybeSoftDeleted(Variable entity)
    {
        // Polecat doesn't have DocumentMetadata for soft-delete check in the same way,
        // so we skip this for now
        return [];
    }
}

/// <summary>
///     Applies an <see cref="IStorageAction{T}" /> return value to the session at runtime. An
///     <see cref="StorageAction.Update" /> of an <see cref="IRevisioned" /> document is written with
///     <c>UpdateRevision(entity, entity.Version + 1)</c>, the same as a compiled <c>Update&lt;T&gt;</c> return value
/// </summary>
public static class PolecatStorageActionApplier
{
    public static void ApplyAction<T>(IDocumentSession session, IStorageAction<T> action) where T : notnull
    {
        if (action.Entity == null) return;

        switch (action.Action)
        {
            case StorageAction.Delete:
                session.Delete(action.Entity);
                break;
            case StorageAction.Insert:
                session.Insert(action.Entity);
                break;
            case StorageAction.Store:
                session.Store(action.Entity);
                break;
            case StorageAction.Update:
                // GH-6067: the runtime twin of UpdateEntityRevisionFrame (GH-6035). A revisioned document
                // moves to the revision after the one it carries, or the commit fails with the store's
                // ConcurrencyException if another writer got there first
                if (action.Entity is IRevisioned revisioned)
                {
                    session.UpdateRevision(action.Entity, revisioned.Version + 1);
                }
                else
                {
                    session.Update(action.Entity);
                }

                break;
        }
    }
}

// GH-6551. The commit an OnCommitFailed method catches a failure of
internal class DocumentSessionSaveChanges : MethodCall, Wolverine.Persistence.ICommitFrame
{
    public DocumentSessionSaveChanges() : base(typeof(IDocumentSession), ReflectionHelper.GetMethod<IDocumentSession>(x => x.SaveChangesAsync(default))!)
    {
        CommentText = "Save all pending changes to this Polecat session";
    }
}
