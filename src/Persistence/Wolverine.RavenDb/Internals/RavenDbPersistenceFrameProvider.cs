using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Expressions;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Wolverine.Configuration;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using MethodCall = JasperFx.CodeGeneration.Frames.MethodCall;

namespace Wolverine.RavenDb.Internals;

public class RavenDbPersistenceFrameProvider : IPersistenceFrameProvider, IActorPersistenceSupport
{
    public Frame[] DetermineFrameToNullOutMaybeSoftDeleted(Variable entity) => [];
    
    public void ApplyTransactionSupport(IChain chain, IServiceContainer container)
    {
        if (!chain.Middleware.OfType<TransactionalFrame>().Any())
        {
            chain.Middleware.Add(new TransactionalFrame(chain));

            if (chain is not SagaChain)
            {
                // GH-6824: the incoming envelope is marked Handled in the same save as the handler's work
                chain.Postprocessors.Add(new QueueInboxMarkFrame());
                chain.Postprocessors.Add(new SaveChangesFrame());
                chain.Postprocessors.Add(RavenDbOutboxFlushing.BuildFrame());
            }
        }
    }

    public void ApplyTransactionSupport(IChain chain, IServiceContainer container, Type entityType)
    {
        ApplyTransactionSupport(chain, container);
    }

    /// <summary>
    /// GH-4631. RavenDb claims ORDINARY chains — an <see cref="IAsyncDocumentSession"/> dependency or an
    /// <c>IRavenDbOp</c> return — so it genuinely co-applies with EF Core on a handler that takes both,
    /// and a designation has to be able to resolve here or that handler could not be built at all.
    /// RavenDb is designated by its own session or store interface.
    /// </summary>
    public bool OwnsStorageType(Type storageType, IServiceContainer container)
    {
        return storageType.CanBeCastTo<IAsyncDocumentSession>()
               || storageType.CanBeCastTo<IDocumentSession>()
               || storageType.CanBeCastTo<IDocumentStore>();
    }

    public bool CanApply(IChain chain, IServiceContainer container)
    {
        if (chain is SagaChain)
        {
            return true;
        }

        if (chain.ReturnVariablesOfType<IRavenDbOp>().Any()) return true;

        var serviceDependencies = chain
            .ServiceDependencies(container, new []{typeof(IAsyncDocumentSession)}.ToArray());
        return serviceDependencies.Any(x => x == typeof(IAsyncDocumentSession));
    }

    // RavenDb can persist any document, so CanPersist claims every type. Yield to selective
    // providers (EF Core) for the entity types they actually map, regardless of the order the
    // integrations were registered in
    public bool IsCatchAll => true;

    // GH-5572: completed sagas can be retained
    public SagaRetentionSupport SagaRetentionSupportFor(Type sagaType, IServiceContainer container) => SagaRetentionSupport.Supported;

    public bool CanPersist(Type entityType, IServiceContainer container, out Type persistenceService)
    {
        persistenceService = typeof(IAsyncDocumentSession);
        return true;
    }

    public Type DetermineSagaIdType(Type sagaType, IServiceContainer container)
    {
        return typeof(string);
    }

    MemberInfo? IPersistenceFrameProvider.DetermineIdentityMember(Type entityType, IChain chain, IServiceContainer container)
    {
        return container.GetInstance<IDocumentStore>().Conventions.GetIdentityProperty(entityType);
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

    public Frame DetermineInsertFrame(Variable saga, IServiceContainer container)
    {
        var call = MethodCall.For<IAsyncDocumentSession>(x => x.StoreAsync(null, default));
        call.Arguments[0] = saga;
        return call;
    }

    public Frame CommitUnitOfWorkFrame(Variable saga, IServiceContainer container)
    {
        // GH-6824: the incoming envelope is marked Handled in the same save as the saga. GH-6952: an actor's change
        // vector is kept with the copy its slot holds in memory
        return new SagaSaveChangesFrame
        {
            Actor = saga.VariableType.CanBeCastTo<Wolverine.Actors.IActorSaga>() ? saga : null
        };
    }

    // GH-6952. Every save of a saga runs under the session's optimistic concurrency, and an actor's copy in memory is
    // entered into the next session at the change vector it was saved at, so a stale copy is always refused
    public string? WhyActorIsNotSupported(Type actorType, IServiceContainer container) => null;

    public Frame DetermineActorLoadFrame(IServiceContainer container, Type actorType, Variable actorId)
    {
        return new LoadDocumentFrame(actorType, actorId) { InMemoryActor = true };
    }

    // GH-6952. Load an actor document, with its change vector, for a slot loading its actors at start
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Actor types are classes rooted by handler discovery, and a generic method closed over a reference type shares canonical code.")]
    [UnconditionalSuppressMessage("Trimming", "IL2060",
        Justification = "Actor types are rooted by handler discovery.")]
    public async Task<Saga?> LoadActorAsync(IWolverineRuntime runtime, Type actorType, object id, string? tenantId,
        CancellationToken token)
    {
        if (runtime.Services.GetService(typeof(IDocumentStore)) is not IDocumentStore store) return null;

        using var session = store.OpenAsyncSession();
        var method = typeof(RavenDbPersistenceFrameProvider)
            .GetMethod(nameof(loadActorAsync), BindingFlags.Static | BindingFlags.NonPublic)!
            .MakeGenericMethod(actorType);

        return await ((Task<Saga?>)method.Invoke(null, [session, id.ToString()!, token])!).ConfigureAwait(false);
    }

    private static async Task<Saga?> loadActorAsync<TActor>(IAsyncDocumentSession session, string id,
        CancellationToken token) where TActor : Saga
    {
        var actor = await session.LoadAsync<TActor>(id, token).ConfigureAwait(false);
        if (actor != null) RavenDbActorMemory.Remember(session, actor);
        return actor;
    }

    public Frame DetermineUpdateFrame(Variable saga, IServiceContainer container)
    {
        // TODO -- try to do this with just a comment frame
        var call = MethodCall.For<IAsyncDocumentSession>(x => x.StoreAsync(null, default));
        call.Arguments[0] = saga;
        return call;
    }

    public Frame DetermineDeleteFrame(Variable sagaId, Variable saga, IServiceContainer container)
    {
        return new DeleteDocumentFrame(saga);
    }

    public Frame DetermineStoreFrame(Variable saga, IServiceContainer container)
    {
        return DetermineUpdateFrame(saga, container);
    }

    public Frame DetermineDeleteFrame(Variable variable, IServiceContainer container)
    {
        return new DeleteDocumentFrame(variable);
    }

    // MakeGenericMethod over a runtime-resolved entity type at codegen time.
    // Same chunk P (saga frame providers) pattern: AOT-clean apps run pre-
    // generated frames in TypeLoadMode.Static; this Dynamic-mode codegen
    // helper is bypassed.
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "RavenDbStorageActionApplier.ApplyAction<T> closed over runtime entityType during Dynamic codegen; AOT consumers run pre-generated frames in TypeLoadMode.Static. See AOT guide.")]
    public Frame DetermineStorageActionFrame(Type entityType, Variable action, IServiceContainer container)
    {
        var method = typeof(RavenDbStorageActionApplier).GetMethod("ApplyAction")!
            .MakeGenericMethod(entityType);

        var call = new MethodCall(typeof(RavenDbStorageActionApplier), method);
        call.Arguments[1] = action;

        return call;
    }
}

public static class RavenDbStorageActionApplier
{
    public static async Task ApplyAction<T>(IAsyncDocumentSession session, IStorageAction<T> action)
    {
        if (action.Entity == null) return;
        
        switch (action.Action)
        {
            case StorageAction.Delete:
                session.Delete(action.Entity!);
                break;
            case StorageAction.Insert:
            case StorageAction.Store:
            case StorageAction.Update:
                await session.StoreAsync(action.Entity);
                break;
        }
    }
}


internal class DeleteDocumentFrame : SyncFrame
{
    private readonly Variable _saga;
    private Variable _session = null!;

    public DeleteDocumentFrame(Variable saga)
    {
        _saga = saga;
        uses.Add(_saga);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IAsyncDocumentSession));
        yield return _session;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"{_session.Usage}.Delete({_saga.Usage});");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6841. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"{_session.FSharpUsage}.Delete({_saga.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}
