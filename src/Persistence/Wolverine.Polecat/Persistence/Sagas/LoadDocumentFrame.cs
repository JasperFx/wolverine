using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Polecat;

namespace Wolverine.Polecat.Persistence.Sagas;

internal class LoadDocumentFrame : AsyncFrame, Wolverine.Polecat.Codegen.IBatchableFrame
{
    private static readonly Type[] _batchableIdTypes = [typeof(Guid), typeof(string), typeof(int), typeof(long)];
    private Variable? _batchQuery;
    private Variable? _batchQueryItem;

    public const string ExpectedSagaRevision = "expectedSagaRevision";

    private readonly Variable _sagaId;
    private readonly string? _valuePropertyName;
    private Variable? _cancellation;
    private Variable? _session;

    public LoadDocumentFrame(Type sagaType, Variable sagaId)
    {
        // Detect StronglyTypedId but do NOT create MemberAccessVariable here
        // (that would introduce a circular dependency in the variable resolution graph).
        // Instead, record the property name and unwrap at code generation time.
        // GH-6747: a raw DateOnly id is a scalar too, loaded through LoadAsync<T>(object). It is no single-value
        // wrapper, so ValueTypeInfo refused it and code generation threw
        if (sagaId.VariableType != typeof(Guid) && sagaId.VariableType != typeof(string) &&
            sagaId.VariableType != typeof(int) && sagaId.VariableType != typeof(long) &&
            sagaId.VariableType != typeof(DateOnly))
        {
            var valueType = ValueTypeInfo.ForType(sagaId.VariableType);
            if (valueType != null)
            {
                _valuePropertyName = valueType.ValueProperty.Name;
            }
        }

        _sagaId = sagaId;
        uses.Add(sagaId);

        var usage = $"{Variable.DefaultArgName(sagaType)}_{sagaId.Usage.Split('.').Last()}";
        Saga = new Variable(sagaType, usage, this);
    }

    public Variable Saga { get; }

    /// <summary>
    ///     GH-6729. Whether this load can join a batched query: Polecat's batched <c>Load&lt;T&gt;</c> takes a
    ///     <c>Guid</c>, <c>string</c>, <c>int</c> or <c>long</c>, so an id of another type (a nullable one, say) stays a
    ///     standalone <c>LoadAsync</c>, and so does an actor, whose copy in memory comes first. GH-6747: a <c>DateOnly</c>
    ///     id stays standalone as well: Polecat 6.3.0 stores DateOnly ids, but its batched query has no Load&lt;T&gt;(DateOnly).
    /// </summary>
    public bool CanBatch => !InMemoryActor && _batchableIdTypes.Contains(rawIdType);

    private Type rawIdType => _valuePropertyName != null
        ? _sagaId.VariableType.GetProperty(_valuePropertyName)!.PropertyType
        : _sagaId.VariableType;

    private string idExpression => _valuePropertyName != null
        ? $"{_sagaId.Usage}.{_valuePropertyName}"
        : _sagaId.Usage;

    private string fsharpIdExpression => _valuePropertyName != null
        ? $"{_sagaId.FSharpUsage}.{_valuePropertyName}"
        : _sagaId.FSharpUsage;

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        _batchQuery = batchQuery;
        _batchQueryItem = new Variable(typeof(Task<>).MakeGenericType(Saga.VariableType), Saga.Usage + "_BatchItem",
            this);
    }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null) return;

        writer.WriteLine(
            $"var {_batchQueryItem.Usage} = {_batchQuery!.Usage}.Load<{Saga.VariableType.FullNameInCode()}>({idExpression});");
    }

    public void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null) return;

        writer.WriteLine(
            $"let {_batchQueryItem.Usage} = {_batchQuery!.FSharpUsage}.Load<{Saga.VariableType.FSharpName()}>({fsharpIdExpression})");
    }

    // GH-6572. An [Entity] document is loaded by this frame as well as a saga, so the comment says which
    private string loadComment => Saga.VariableType.CanBeCastTo<Saga>()
        ? "Try to load the existing saga document"
        : "Try to load the entity document";

    /// <summary>
    ///     GH-6258. Resolve an actor: the copy its slot keeps in memory, or else the stored document
    /// </summary>
    public bool InMemoryActor { get; set; }

    private Variable? _context;

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        yield return _sagaId;

        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;

        if (_batchQuery != null)
        {
            yield return _batchQuery;
        }

        if (InMemoryActor)
        {
            _context = chain.FindVariable(typeof(Wolverine.Runtime.MessageContext));
            yield return _context;
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");

        if (_batchQueryItem != null)
        {
            // GH-6729: the load joined the batched query, which has run by now
            writer.WriteComment(loadComment + ", from the batched query");
            writer.Write($"var {Saga.Usage} = await {_batchQueryItem.Usage}.ConfigureAwait(false);");
        }
        else
        {
            writer.WriteComment(loadComment);

            // GH-6258: an actor's copy kept in memory by its slot comes first
            var inMemory = InMemoryActor
                ? $"{typeof(Wolverine.Actors.ActorMemory).FullNameInCode()}.{nameof(Wolverine.Actors.ActorMemory.TakeInMemory)}<{Saga.VariableType.FullNameInCode()}>({_context!.Usage}) ?? "
                : "";

            // For StronglyTypedId, idExpression unwraps to the underlying value (e.g., sagaId.Value)
            writer.Write(
                $"var {Saga.Usage} = {inMemory}await {_session!.Usage}.LoadAsync<{Saga.VariableType.FullNameInCode()}>({idExpression}, {_cancellation!.Usage}).ConfigureAwait(false);");
        }

        // GH-5658: a revisioned saga is updated at the revision after the one it was loaded with, the way
        // Wolverine's Marten saga storage does it. Polecat turns on numeric revisions for an IRevisioned
        // document, so a plain Update() of the loaded saga fails its concurrency check.
        if (Saga.VariableType.CanBeCastTo<IRevisioned>() && Saga.VariableType.CanBeCastTo<Saga>())
        {
            writer.WriteComment($"{Saga.VariableType.FullNameInCode()} implements {typeof(IRevisioned).FullNameInCode()}, so Wolverine will try to update based on the revision as a concurrency protection");
            writer.Write($"var {ExpectedSagaRevision} = 0;");
            writer.Write($"BLOCK:if ({Saga.Usage} != null)");
            writer.Write($"{ExpectedSagaRevision} = {Saga.Usage}.{nameof(IRevisioned.Version)} + 1;");
            writer.FinishBlock();
        }

        Next?.GenerateCode(method, writer);
    }

    private string fsharpLoad =>
        $"{_session!.FSharpUsage}.LoadAsync<{Saga.VariableType.FSharpName()}>({fsharpIdExpression}, {_cancellation!.FSharpUsage})";

    /// <summary>
    ///     GH-6411. The F# form of <see cref="GenerateCode" />. F# has no null-coalescing operator and no reassignment of
    ///     a plain binding, so the in-memory copy and the expected revision are each one expression.
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment(loadComment);

        var sagaType = Saga.VariableType.FSharpName();

        if (_batchQueryItem != null)
        {
            writer.WriteLine($"let! {Saga.Usage} = {_batchQueryItem.FSharpUsage}");
        }
        else if (InMemoryActor)
        {
            var inMemory = $"{Saga.Usage}_inMemory";
            writer.WriteLine(
                $"let {inMemory} = {typeof(Wolverine.Actors.ActorMemory).FSharpName()}.{nameof(Wolverine.Actors.ActorMemory.TakeInMemory)}<{sagaType}>({_context!.FSharpUsage})");
            writer.WriteLine(
                $"let! {Saga.Usage} = if isNull (box {inMemory}) then {fsharpLoad} else System.Threading.Tasks.Task.FromResult<{sagaType}>({inMemory})");
        }
        else
        {
            writer.WriteLine($"let! {Saga.Usage} = {fsharpLoad}");
        }

        if (Saga.VariableType.CanBeCastTo<IRevisioned>() && Saga.VariableType.CanBeCastTo<Saga>())
        {
            writer.WriteComment($"{sagaType} implements {typeof(IRevisioned).FSharpName()}, so Wolverine will try to update based on the revision as a concurrency protection");
            writer.WriteLine(
                $"let {ExpectedSagaRevision} = if isNull (box {Saga.Usage}) then 0 else {Saga.Usage}.{nameof(IRevisioned.Version)} + 1");
        }

        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     GH-5658: stores an <see cref="IRevisioned" /> saga at the revision captured by <see cref="LoadDocumentFrame" />
/// </summary>
internal class UpdateSagaRevisionFrame : SyncFrame
{
    private Variable? _session;

    public UpdateSagaRevisionFrame(Variable saga)
    {
        Saga = saga;
    }

    public Variable Saga { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment("Register the document operation with the current session against the expected *final* revision");
        writer.Write($"{_session!.Usage}.{nameof(IDocumentOperations.UpdateRevision)}({Saga.Usage}, {LoadDocumentFrame.ExpectedSagaRevision});");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6411. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment("Register the document operation with the current session against the expected *final* revision");
        writer.WriteLine($"{_session!.FSharpUsage}.{nameof(IDocumentOperations.UpdateRevision)}({Saga.FSharpUsage}, {LoadDocumentFrame.ExpectedSagaRevision})");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     GH-7110. Saves an actor, or deletes a completed one, against the revision its copy was loaded or last saved at. The
///     commit fails with a <see cref="JasperFx.ConcurrencyException" /> when the document was changed since, and also when
///     it is gone.
///     <para>
///         <c>UpdateRevision()</c>, which a saga is saved with, inserts a document that is not there, so an actor another
///         node had completed came back. <c>Update()</c> never inserts. Polecat has no delete with an expected revision yet, so
///         a completed actor is updated first, for the same check, and deleted in the same transaction
///     </para>
/// </summary>
internal class WriteActorRevisionFrame : SyncFrame
{
    private readonly Variable _actor;
    private readonly bool _isCompleted;
    private Variable? _session;

    public WriteActorRevisionFrame(Variable actor, bool isCompleted)
    {
        _actor = actor;
        _isCompleted = isCompleted;
    }

    private string comment => _isCompleted
        ? "Delete the completed actor's document. The update before it fails the commit unless the document is still at the revision of this copy"
        : "Update the actor's document if it is still there, and still at the revision of this copy";

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment(comment);
        writer.Write($"{_actor.Usage}.{nameof(IRevisioned.Version)} = {LoadDocumentFrame.ExpectedSagaRevision};");
        writer.Write($"{_session!.Usage}.{nameof(IDocumentOperations.Update)}({_actor.Usage});");
        if (_isCompleted) writer.Write($"{_session.Usage}.{nameof(IDocumentOperations.Delete)}({_actor.Usage});");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment(comment);
        writer.WriteLine($"{_actor.FSharpUsage}.{nameof(IRevisioned.Version)} <- {LoadDocumentFrame.ExpectedSagaRevision}");
        writer.WriteLine($"{_session!.FSharpUsage}.{nameof(IDocumentOperations.Update)}({_actor.FSharpUsage})");
        if (_isCompleted) writer.WriteLine($"{_session.FSharpUsage}.{nameof(IDocumentOperations.Delete)}({_actor.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}
