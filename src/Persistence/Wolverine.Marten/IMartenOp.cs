using System.Linq.Expressions;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Events;
using Marten;
using Marten.Events;
using Marten.Internal.Sessions;
using Wolverine.Configuration;
using Wolverine.Marten.Persistence.Sagas;
using Wolverine.Marten.Requirements;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Marten;

#region sample_imartenop
/// <summary>
/// Interface for any kind of Marten related side effect
/// </summary>
public interface IMartenOp : ISideEffect
{
    void Execute(IDocumentSession session);
}

#endregion

/// <summary>
/// A Marten side effect that can be pointed at a tenant other than the one the current
/// session belongs to
/// </summary>
public interface ITenantedMartenOp : IMartenOp
{
    /// <summary>
    /// Optional tenant id. When set, the operation is applied through IDocumentSession.ForTenant()
    /// </summary>
    string? TenantId { get; set; }
}

public static class MartenOpExtensions
{
    /// <summary>
    /// Scope this Marten side effect to a specific tenant, as an alternative to the
    /// tenantId overloads on the MartenOps factory methods
    /// </summary>
    /// <param name="op"></param>
    /// <param name="tenantId"></param>
    /// <returns>The same op, so this can be chained onto a MartenOps call</returns>
    public static TOp ForTenant<TOp>(this TOp op, string tenantId) where TOp : ITenantedMartenOp
    {
        if (tenantId == null)
        {
            throw new ArgumentNullException(nameof(tenantId));
        }

        op.TenantId = tenantId;
        return op;
    }
}

internal class MartenOpPolicy : IChainPolicy
{
    public void Apply(IReadOnlyList<IChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains)
        {
            var collections = chain.ReturnVariablesOfType<IEnumerable<IMartenOp>>().ToArray();

            // A single IMartenOp return is an ISideEffect — Wolverine already generates the Execute()
            // call — but it still needs Marten transaction support so SaveChangesAsync actually runs.
            // Without it the op is applied to the session and then silently dropped unless the app
            // happens to have AutoApplyTransactions enabled. Collections were already handled below;
            // single returns were not, so e.g. a handler returning MartenOps.StartStream(...) never
            // persisted. ApplyTransactionSupport is idempotent, so this composes with aggregate
            // handlers / AutoApplyTransactions. GH-3025.
            var singles = chain.ReturnVariablesOfType<IMartenOp>().ToArray();

            // A compound handler that loads an IEventStream<T> (typically via FetchForWriting in a
            // Load/LoadAsync method) and appends to it needs Marten transaction support so SaveChangesAsync
            // flushes the appended events. Without it the append is silently dropped unless the app has
            // AutoApplyTransactions enabled — inconsistent with single IMartenOp returns (above) and
            // [AggregateHandler]. Detect by an IEventStream<T> handler parameter. ApplyTransactionSupport is
            // idempotent, so this composes with the aggregate workflow (which also uses IEventStream<T>) and
            // with AutoApplyTransactions. GH-3032.
            var appendsToEventStream = chain.HandlerCalls()
                .Any(call => call.Method.GetParameters().Any(p => p.ParameterType.Closes(typeof(IEventStream<>))));

            if (collections.Any() || singles.Any() || appendsToEventStream)
            {
                new MartenPersistenceFrameProvider().ApplyTransactionSupport(chain, container);

                // GH-3911: mark the chain too, not just apply the middleware. ApplyTransactionSupport
                // ends the generated code in SaveChangesAsync, so a chain that reports
                // IsTransactional = false there is lying to every IChainPolicy / IHttpPolicy keying on
                // the flag - the same disagreement GH-3893 fixed for [WriteAggregate].
                //
                // This was previously left alone because setting it from an IChainPolicy made whether
                // EagerIdempotencyOnNonTransactionalChains fired depend on the order the user called
                // AutoApplyIdempotencyOnNonTransactionalHandlers() relative to IntegrateWithWolverine().
                // That policy is now always applied LAST (HandlerGraph.handlerPolicies), so the order
                // no longer decides anything and the flag can be honest.
                chain.IsTransactional = true;
            }

            // Only collections need the explicit foreach-Execute frame; single IMartenOp returns are
            // executed by the ISideEffect machinery (adding a frame here would double-execute).
            foreach (var collection in collections)
            {
                collection.UseReturnAction(v => new ForEachMartenOpFrame(v));
            }
        }
    }
}

internal class ForEachMartenOpFrame : SyncFrame
{
    private readonly Variable _collection;
    private Variable _session = null!;

    public ForEachMartenOpFrame(Variable collection)
    {
        _collection = collection;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;
        yield return _collection;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Apply each Marten op to the current document session");
        writer.Write($"foreach (var item_of_{_collection.Usage} in {_collection.Usage}) item_of_{_collection.Usage}.{nameof(IMartenOp.Execute)}({_session.Usage});");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6753. A handler returning a sequence of Marten ops, in F#</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Apply each Marten op to the current document session");
        writer.Write($"for item_of_{_collection.Usage} in {_collection.FSharpUsage} do item_of_{_collection.Usage}.{nameof(IMartenOp.Execute)}({_session.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
/// Access to Marten related side effect return values from message handlers
/// </summary>
public static partial class MartenOps
{
    /// <summary>
    /// Return a side effect of storing the specified document in Marten
    /// </summary>
    /// <param name="document"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static StoreDoc<T> Store<T>(T document) where T : notnull
    {
        if (document == null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return new StoreDoc<T>(document);
    }

    /// <summary>
    /// Return a side effect of storing many documents of a specific document type in Marten
    /// </summary>
    /// <param name="documents"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static StoreManyDocs<T> StoreMany<T>(params T[] documents) where T : notnull
    {
        if (documents == null)
        {
            throw new ArgumentNullException(nameof(documents));
        }

        return new StoreManyDocs<T>(documents);
    }

    /// <summary>
    /// Return a side effect of storing an enumerable of potentially mixed document types in Marten
    /// </summary>
    /// <param name="documents"></param>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static StoreObjects StoreObjects(params object[] documents)
    {
        if (documents == null)
        {
            throw new ArgumentNullException(nameof(documents));
        }

        return new StoreObjects(documents);
    }

    /// <summary>
    /// Return a side effect of inserting the specified document in Marten
    /// </summary>
    /// <param name="document"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static InsertDoc<T> Insert<T>(T document) where T : notnull
    {
        if (document == null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return new InsertDoc<T>(document);
    }

    /// <summary>
    /// Return a side effect of updating the specified document in Marten
    /// </summary>
    /// <param name="document"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static UpdateDoc<T> Update<T>(T document) where T : notnull
    {
        if (document == null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return new UpdateDoc<T>(document);
    }

    /// <summary>
    /// Return a side effect of deleting the specified document in Marten
    /// </summary>
    /// <param name="document"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static DeleteDoc<T> Delete<T>(T document) where T : notnull
    {
        if (document == null)
        {
            throw new ArgumentNullException(nameof(document));
        }

        return new DeleteDoc<T>(document);
    }

    /// <summary>
    /// Return a side effect of deleting the specified document in Marten by id
    /// </summary>
    /// <param name="id"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static DeleteDocById<T> Delete<T>(string id) where T : notnull
    {
        if (id == null)
        {
            throw new ArgumentNullException(nameof(id));
        }

        return new DeleteDocById<T>(id);
    }

    /// <summary>
    /// Return a side effect of deleting the specified document in Marten by id
    /// </summary>
    /// <param name="id"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static DeleteDocById<T> Delete<T>(Guid id) where T : notnull
    {
        return new DeleteDocById<T>(id);
    }

    /// <summary>
    /// Return a side effect of deleting the specified document in Marten by id
    /// </summary>
    /// <param name="id"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static DeleteDocById<T> Delete<T>(int id) where T : notnull
    {
        return new DeleteDocById<T>(id);
    }

    /// <summary>
    /// Return a side effect of deleting the specified document in Marten by id
    /// </summary>
    /// <param name="id"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static DeleteDocById<T> Delete<T>(long id) where T : notnull
    {
        return new DeleteDocById<T>(id);
    }

    /// <summary>
    /// Return a side effect of deleting the specified document in Marten by id
    /// </summary>
    /// <param name="id"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static DeleteDocById<T> Delete<T>(object id) where T : notnull
    {
        if (id == null)
        {
            throw new ArgumentNullException(nameof(id));
        }

        return new DeleteDocById<T>(id);
    }

    /// <summary>
    /// Return a side effect of deleting documents that match the provided filter
    /// </summary>
    /// <param name="expression"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    /// <exception cref="ArgumentNullException"></exception>
    public static DeleteDocWhere<T> DeleteWhere<T>(Expression<Func<T, bool>> expression) where T : notnull
    {
        if (expression == null)
        {
            throw new ArgumentNullException(nameof(expression));
        }

        return new DeleteDocWhere<T>(expression);
    }

    /// <summary>
    /// Return a side effect of starting a new event stream in Marten
    /// </summary>
    /// <param name="streamId"></param>
    /// <param name="events"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static StartStream<T> StartStream<T>(Guid streamId, params object[] events) where T : class
    {
        return new StartStream<T>(streamId, events);
    }

    /// <summary>
    /// Return a side effect of starting a new event stream in Marten. This overload
    /// creates a sequential Guid for the new stream that can be accessed from the
    /// return value
    /// </summary>
    /// <param name="events"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static IStartStream StartStream<T>(params object[] events) where T : class
    {
        var streamId = SequentialGuid.NextPostgresOrder();
        return new StartStream<T>(streamId, events);
    }

    /// <summary>
    /// Return a side effect of starting a new event stream in Marten
    /// </summary>
    /// <param name="streamKey"></param>
    /// <param name="events"></param>
    /// <typeparam name="T"></typeparam>
    /// <returns></returns>
    public static IStartStream StartStream<T>(string streamKey, params object[] events) where T : class
    {
        return new StartStream<T>(streamKey, events);
    }

    // ---- Tenant-scoped overloads ----

    /// <summary>
    /// Return a side effect of storing the specified document in Marten, scoped to a specific tenant
    /// </summary>
    public static StoreDoc<T> Store<T>(T document, string tenantId) where T : notnull
    {
        if (document == null) throw new ArgumentNullException(nameof(document));
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new StoreDoc<T>(document, tenantId);
    }

    /// <summary>
    /// Return a side effect of storing many documents in Marten, scoped to a specific tenant
    /// </summary>
    public static StoreManyDocs<T> StoreMany<T>(string tenantId, params T[] documents) where T : notnull
    {
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        if (documents == null) throw new ArgumentNullException(nameof(documents));
        return new StoreManyDocs<T>(tenantId, documents);
    }

    /// <summary>
    /// Return a side effect of storing mixed document types in Marten, scoped to a specific tenant
    /// </summary>
    public static StoreObjects StoreObjects(string tenantId, params object[] documents)
    {
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        if (documents == null) throw new ArgumentNullException(nameof(documents));
        return new StoreObjects(tenantId, documents);
    }

    /// <summary>
    /// Return a side effect of inserting the specified document in Marten, scoped to a specific tenant
    /// </summary>
    public static InsertDoc<T> Insert<T>(T document, string tenantId) where T : notnull
    {
        if (document == null) throw new ArgumentNullException(nameof(document));
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new InsertDoc<T>(document, tenantId);
    }

    /// <summary>
    /// Return a side effect of updating the specified document in Marten, scoped to a specific tenant
    /// </summary>
    public static UpdateDoc<T> Update<T>(T document, string tenantId) where T : notnull
    {
        if (document == null) throw new ArgumentNullException(nameof(document));
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new UpdateDoc<T>(document, tenantId);
    }

    /// <summary>
    /// Return a side effect of deleting the specified document in Marten, scoped to a specific tenant
    /// </summary>
    public static DeleteDoc<T> Delete<T>(T document, string tenantId) where T : notnull
    {
        if (document == null) throw new ArgumentNullException(nameof(document));
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new DeleteDoc<T>(document, tenantId);
    }

    /// <summary>
    /// Return a side effect of deleting a document by string id in Marten, scoped to a specific tenant
    /// </summary>
    public static DeleteDocById<T> Delete<T>(string id, string tenantId) where T : notnull
    {
        if (id == null) throw new ArgumentNullException(nameof(id));
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new DeleteDocById<T>(id, tenantId);
    }

    /// <summary>
    /// Return a side effect of deleting a document by Guid id in Marten, scoped to a specific tenant
    /// </summary>
    public static DeleteDocById<T> Delete<T>(Guid id, string tenantId) where T : notnull
    {
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new DeleteDocById<T>(id, tenantId);
    }

    /// <summary>
    /// Return a side effect of deleting a document by int id in Marten, scoped to a specific tenant
    /// </summary>
    public static DeleteDocById<T> Delete<T>(int id, string tenantId) where T : notnull
    {
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new DeleteDocById<T>(id, tenantId);
    }

    /// <summary>
    /// Return a side effect of deleting a document by long id in Marten, scoped to a specific tenant
    /// </summary>
    public static DeleteDocById<T> Delete<T>(long id, string tenantId) where T : notnull
    {
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new DeleteDocById<T>(id, tenantId);
    }

    /// <summary>
    /// Return a side effect of deleting documents matching a filter in Marten, scoped to a specific tenant
    /// </summary>
    public static DeleteDocWhere<T> DeleteWhere<T>(Expression<Func<T, bool>> expression, string tenantId) where T : notnull
    {
        if (expression == null) throw new ArgumentNullException(nameof(expression));
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new DeleteDocWhere<T>(expression, tenantId);
    }

    /// <summary>
    /// Return a side effect of starting a new event stream in Marten, scoped to a specific tenant
    /// </summary>
    public static StartStream<T> StartStream<T>(Guid streamId, string tenantId, params object[] events) where T : class
    {
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new StartStream<T>(streamId, events) { TenantId = tenantId };
    }

    /// <summary>
    /// Return a side effect of starting a new event stream in Marten with a string key, scoped to a specific tenant
    /// </summary>
    public static IStartStream StartStream<T>(string streamKey, string tenantId, params object[] events) where T : class
    {
        if (tenantId == null) throw new ArgumentNullException(nameof(tenantId));
        return new StartStream<T>(streamKey, events) { TenantId = tenantId };
    }

    /// <summary>
    /// As it says, do nothing
    /// </summary>
    /// <returns></returns>
    public static NoOp Nothing() => new NoOp();

    public static CheckDocument<T> Document<T>() where T : class => new();
}

public class CheckDocument<TDoc> where TDoc : class
{
    public IMartenDataRequirement MustExist<TId>(TId id) where TId : notnull
    {
        return new DocumentExists<TDoc, TId>(id);
    }
    
    public IMartenDataRequirement MustNotExist<TId>(TId id) where TId: notnull
    {
        return new DocumentDoesNotExist<TDoc, TId>(id);
    }
}

/// <summary>
/// Represents a "do nothing" action in cases where you do not need
/// to make any Marten action
/// </summary>
public class NoOp : IMartenOp
{
    public void Execute(IDocumentSession session)
    {
        // nothing
    }
}

public interface IStartStream : IMartenOp, JasperFx.Events.ICarriesEvents
{
    string StreamKey { get; }
    Guid StreamId { get; }

    Type AggregateType { get; }

    IReadOnlyList<object> Events { get; }
}

public class StartStream<T> : IStartStream, ITenantedMartenOp where T : class
{
    public string StreamKey { get; } = string.Empty;
    public Guid StreamId { get; }

    /// <summary>
    /// Optional tenant id. When set, the operation will be scoped to the specified tenant
    /// </summary>
    public string? TenantId { get; set; }

    public StartStream(Guid streamId, params object[] events)
    {
        StreamId = streamId;
        Events.AddRange(events);
    }

    public StartStream(string streamKey, params object[] events)
    {
        StreamKey = streamKey;
        Events.AddRange(events);
    }
    
    public StartStream(Guid streamId, IList<object> events)
    {
        StreamId = streamId;
        Events.AddRange(events);
    }

    public StartStream(string streamKey, IList<object> events)
    {
        StreamKey = streamKey;
        Events.AddRange(events);
    }

    public StartStream<T> With(object[] events)
    {
        Events.AddRange(events);
        return this;
    }

    public StartStream<T> With(object @event)
    {
        Events.Add(@event);
        return this;
    }

    public List<object> Events { get; } = new();


    public void Execute(IDocumentSession session)
    {
        IDocumentOperations target = TenantId != null ? session.ForTenant(TenantId) : session;

        if (target is DocumentSessionBase s && s.Options.Events.StreamIdentity == StreamIdentity.AsString &&
            StreamKey.IsEmpty())
        {
            throw new InvalidOperationException(
                "The event stream identity is string, but the StreamKey is empty or null");
        }

        if (StreamId == Guid.Empty)
        {
            if (StreamKey.IsNotEmpty())
            {
                target.Events.StartStream<T>(StreamKey, Events.ToArray());
            }
            else
            {
                target.Events.StartStream<T>(Events.ToArray());
            }
        }
        else
        {
            target.Events.StartStream<T>(StreamId, Events.ToArray());
        }
    }

    Type IStartStream.AggregateType => typeof(T);

    IReadOnlyList<object> IStartStream.Events => Events;
}

public class StoreDoc<T> : DocumentOp where T : notnull
{
    private readonly T _document;

    public StoreDoc(T document) : base(document)
    {
        _document = document;
    }

    public StoreDoc(T document, string tenantId) : base(document, tenantId)
    {
        _document = document;
    }

    public override void Execute(IDocumentSession session)
    {
        ResolveSession(session).Store(_document);
    }
}

public class StoreManyDocs<T> : DocumentsOp where T : notnull
{
    public StoreManyDocs(params T[] documents) : base(documents.Cast<object>().ToArray()) { }

    public StoreManyDocs(IList<T> documents) : this(documents.ToArray()) { }

    public StoreManyDocs(string tenantId, params T[] documents) : base(tenantId, documents.Cast<object>().ToArray()) { }

    public StoreManyDocs<T> With(T[] documents)
    {
        Documents.AddRange(documents.Cast<object>());
        return this;
    }

    public StoreManyDocs<T> With(T document)
    {
        Documents.Add(document);
        return this;
    }

    public override void Execute(IDocumentSession session)
    {
        ResolveSession(session).Store(Documents.Cast<T>());
    }
}

public class StoreObjects : DocumentsOp
{
    public StoreObjects(params object[] documents) : base(documents) { }

    public StoreObjects(IList<object> documents) : this(documents.ToArray()) { }

    public StoreObjects(string tenantId, params object[] documents) : base(tenantId, documents) { }

    public StoreObjects With(object[] documents)
    {
        Documents.AddRange(documents);
        return this;
    }

    public StoreObjects With(object document)
    {
        Documents.Add(document);
        return this;
    }

    public override void Execute(IDocumentSession session)
    {
        ResolveSession(session).StoreObjects(Documents);
    }
}

public class InsertDoc<T> : DocumentOp where T : notnull
{
    private readonly T _document;

    public InsertDoc(T document) : base(document)
    {
        _document = document;
    }

    public InsertDoc(T document, string tenantId) : base(document, tenantId)
    {
        _document = document;
    }

    public override void Execute(IDocumentSession session)
    {
        ResolveSession(session).Insert(_document);
    }
}

public class UpdateDoc<T> : DocumentOp where T : notnull
{
    private readonly T _document;

    public UpdateDoc(T document) : base(document)
    {
        _document = document;
    }

    public UpdateDoc(T document, string tenantId) : base(document, tenantId)
    {
        _document = document;
    }

    public override void Execute(IDocumentSession session)
    {
        ResolveSession(session).Update(_document);
    }
}

public class DeleteDoc<T> : DocumentOp where T : notnull
{
    private readonly T _document;

    public DeleteDoc(T document) : base(document)
    {
        _document = document;
    }

    public DeleteDoc(T document, string tenantId) : base(document, tenantId)
    {
        _document = document;
    }

    public override void Execute(IDocumentSession session)
    {
        ResolveSession(session).Delete(_document);
    }
}

public class DeleteDocById<T> : ITenantedMartenOp where T : notnull
{
    private readonly object _id;

    /// <summary>
    /// Optional tenant id. When set, the operation will be scoped to the specified tenant
    /// </summary>
    public string? TenantId { get; set; }

    public DeleteDocById(object id)
    {
        _id = id;
    }

    public DeleteDocById(object id, string tenantId) : this(id)
    {
        TenantId = tenantId;
    }

    public void Execute(IDocumentSession session)
    {
        IDocumentOperations target = TenantId != null ? session.ForTenant(TenantId) : session;
        switch (_id)
        {
            case string idAsString:
                target.Delete<T>(idAsString);
                break;
            case Guid idAsGuid:
                target.Delete<T>(idAsGuid);
                break;
            case long idAsLong:
                target.Delete<T>(idAsLong);
                break;
            case int idAsInt:
                target.Delete<T>(idAsInt);
                break;
            default:
                target.Delete<T>(_id);
                break;
        }
    }
}

public class DeleteDocWhere<T> : ITenantedMartenOp where T : notnull
{
    private readonly Expression<Func<T, bool>> _expression;

    /// <summary>
    /// Optional tenant id. When set, the operation will be scoped to the specified tenant
    /// </summary>
    public string? TenantId { get; set; }

    public DeleteDocWhere(Expression<Func<T, bool>> expression)
    {
        _expression = expression;
    }

    public DeleteDocWhere(Expression<Func<T, bool>> expression, string tenantId) : this(expression)
    {
        TenantId = tenantId;
    }

    public void Execute(IDocumentSession session)
    {
        IDocumentOperations target = TenantId != null ? session.ForTenant(TenantId) : session;
        target.DeleteWhere(_expression);
    }
}

public abstract class DocumentOp : ITenantedMartenOp
{
    public object Document { get; }

    /// <summary>
    /// Optional tenant id. When set, the operation will be scoped to the specified tenant
    /// using IDocumentSession.ForTenant()
    /// </summary>
    public string? TenantId { get; set; }

    protected DocumentOp(object document)
    {
        Document = document;
    }

    protected DocumentOp(object document, string tenantId) : this(document)
    {
        TenantId = tenantId;
    }

    /// <summary>
    /// Resolves the appropriate session, scoped to the tenant if TenantId is set
    /// </summary>
    protected IDocumentOperations ResolveSession(IDocumentSession session)
    {
        return TenantId != null ? session.ForTenant(TenantId) : session;
    }

    public abstract void Execute(IDocumentSession session);
}

public interface IDocumentsOp : ITenantedMartenOp
{
    IReadOnlyList<object> Documents { get; }
}

public abstract class DocumentsOp : IDocumentsOp
{
    public List<object> Documents { get; } = new();

    /// <summary>
    /// Optional tenant id. When set, the operation will be scoped to the specified tenant
    /// using IDocumentSession.ForTenant()
    /// </summary>
    public string? TenantId { get; set; }

    protected DocumentsOp(params object[] documents)
    {
        Documents.AddRange(documents);
    }

    protected DocumentsOp(string tenantId, params object[] documents) : this(documents)
    {
        TenantId = tenantId;
    }

    /// <summary>
    /// Resolves the appropriate session, scoped to the tenant if TenantId is set
    /// </summary>
    protected IDocumentOperations ResolveSession(IDocumentSession session)
    {
        return TenantId != null ? session.ForTenant(TenantId) : session;
    }

    public abstract void Execute(IDocumentSession session);

    IReadOnlyList<object> IDocumentsOp.Documents => Documents;
}
