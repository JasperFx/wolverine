using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Marten;
using Marten.Metadata;
using Wolverine.Marten.Codegen;
using IRevisioned = JasperFx.IRevisioned;

namespace Wolverine.Marten.Persistence.Sagas;

internal class LoadDocumentFrame : AsyncFrame, IBatchableFrame
{
    public const string ExpectedSagaRevision = "expectedSagaRevision";
    private static Type[] _identityTypes = [typeof(int), typeof(long), typeof(string), typeof(Guid)];
    
    private readonly Variable _sagaId;
    private Variable? _cancellation;
    private Variable? _session;
    private Variable? _batchQuery;
    private Variable? _batchQueryItem;

    public LoadDocumentFrame(Type sagaType, Variable sagaId)
    {
        _sagaId = sagaId;
        uses.Add(sagaId);

        var usage = $"{Variable.DefaultArgName(sagaType)}_{sagaId.Usage.Split('.').Last()}";
        Saga = new Variable(sagaType, usage, this);
    }

    public void WriteCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null)
            throw new InvalidOperationException("This frame has not been enlisted in a MartenBatchFrame");

        writer.Write(
            $"var {_batchQueryItem.Usage} = {_batchQuery!.Usage}.Load<{Saga.VariableType.FullNameInCode()}>({_sagaId.Usage});");
        
        // var rawIdentityType = _sagaId.VariableType.IsNullable()
        //     ? _sagaId.VariableType.GetInnerTypeFromNullable()
        //     : _sagaId.VariableType;
        //
        // if (_identityTypes.Contains(rawIdentityType))
        // {
        //
        // }
        // else
        // {
        //     var valueType = ValueTypeInfo.ForType(rawIdentityType);
        //     writer.Write(
        //         $"var {_batchQueryItem.Usage} = {_batchQuery!.Usage}.Load<{Saga.VariableType.FullNameInCode()}>({_sagaId.Usage}.{valueType.ValueProperty.Name});");
        // }
        

    }

    /// <summary>GH-6411. The F# form of <see cref="WriteCodeToEnlistInBatchQuery" /></summary>
    public void WriteFSharpCodeToEnlistInBatchQuery(GeneratedMethod method, ISourceWriter writer)
    {
        if (_batchQueryItem == null)
            throw new InvalidOperationException("This frame has not been enlisted in a MartenBatchFrame");

        writer.WriteLine(
            $"let {_batchQueryItem.Usage} = {_batchQuery!.FSharpUsage}.Load<{Saga.VariableType.FSharpName()}>({_sagaId.FSharpUsage})");
    }

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        _batchQuery = batchQuery;
        _batchQueryItem = new Variable(typeof(Task<>).MakeGenericType(Saga.VariableType), Saga.Usage + "_BatchItem",
            this);
    }


    public Variable Saga { get; }

    // GH-6572. An [Entity] document is loaded by this frame as well as a saga, so the comment says which
    private string loadComment => Saga.VariableType.CanBeCastTo<Saga>()
        ? "Try to load the existing saga document"
        : "Try to load the entity document";

    /// <summary>
    ///     GH-6255. Resolve an actor: the copy its slot keeps in memory, or else the stored document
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
        if (InMemoryActor)
        {
            writer.WriteComment("The actor's copy kept in memory by its slot, or else the stored document");
            writer.Write(
                $"var {Saga.Usage} = {typeof(Wolverine.Actors.ActorMemory).FullNameInCode()}.{nameof(Wolverine.Actors.ActorMemory.TakeInMemory)}<{Saga.VariableType.FullNameInCode()}>({_context!.Usage}) ?? await {_session!.Usage}.LoadAsync<{Saga.VariableType.FullNameInCode()}>({_sagaId.Usage}, {_cancellation!.Usage}).ConfigureAwait(false);");
        }
        else if (_batchQueryItem == null)
        {
            writer.WriteComment(loadComment);
            writer.Write(
                $"var {Saga.Usage} = await {_session!.Usage}.LoadAsync<{Saga.VariableType.FullNameInCode()}>({_sagaId.Usage}, {_cancellation!.Usage}).ConfigureAwait(false);");
        }
        else
        {
            writer.Write(
                $"var {Saga.Usage} = await {_batchQueryItem.Usage}.ConfigureAwait(false);");
        }
        
        if (Saga.VariableType.CanBeCastTo<IRevisioned>() && Saga.VariableType.CanBeCastTo<Saga>())
        {
            writer.WriteComment($"{Saga.VariableType.FullNameInCode()} implements {typeof(IRevisioned).FullNameInCode()}, so Wolverine will try to update based on the revision as a concurrency protection");
            // 0L because IDocumentOperations.UpdateRevision(entity, long revision) takes a long
            // revision parameter, even though IRevisioned.Version is an int. The int saga.Version + 1
            // below widens into this long variable, which then flows to UpdateRevision unchanged.
            writer.Write($"var {ExpectedSagaRevision} = 0L;");
            writer.Write($"BLOCK:if ({Saga.Usage} != null)");
            writer.Write($"{ExpectedSagaRevision} = {Saga.Usage}.{nameof(IRevisioned.Version)} + 1;");
            writer.FinishBlock();
        }
        
        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    ///     GH-6411. The F# form of <see cref="GenerateCode" />. F# has no null-coalescing operator and no reassignment of
    ///     a plain binding, so the in-memory copy and the expected revision are each one expression.
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var sagaType = Saga.VariableType.FSharpName();
        var load = $"{_session!.FSharpUsage}.LoadAsync<{sagaType}>({_sagaId.FSharpUsage}, {_cancellation!.FSharpUsage})";

        writer.WriteLine("");
        if (InMemoryActor)
        {
            var inMemory = $"{Saga.Usage}_inMemory";
            writer.WriteComment("The actor's copy kept in memory by its slot, or else the stored document");
            writer.WriteLine(
                $"let {inMemory} = {typeof(Wolverine.Actors.ActorMemory).FSharpName()}.{nameof(Wolverine.Actors.ActorMemory.TakeInMemory)}<{sagaType}>({_context!.FSharpUsage})");
            writer.WriteLine(
                $"let! {Saga.Usage} = if isNull (box {inMemory}) then {load} else System.Threading.Tasks.Task.FromResult<{sagaType}>({inMemory})");
        }
        else if (_batchQueryItem == null)
        {
            writer.WriteComment(loadComment);
            writer.WriteLine($"let! {Saga.Usage} = {load}");
        }
        else
        {
            writer.WriteLine($"let! {Saga.Usage} = {_batchQueryItem.FSharpUsage}");
        }

        if (Saga.VariableType.CanBeCastTo<IRevisioned>() && Saga.VariableType.CanBeCastTo<Saga>())
        {
            writer.WriteComment($"{sagaType} implements {typeof(IRevisioned).FSharpName()}, so Wolverine will try to update based on the revision as a concurrency protection");
            // A long, because IDocumentOperations.UpdateRevision(entity, long revision) takes one
            writer.WriteLine(
                $"let {ExpectedSagaRevision} = if isNull (box {Saga.Usage}) then 0L else int64 {Saga.Usage}.{nameof(IRevisioned.Version)} + 1L");
        }

        Next?.GenerateFSharpCode(method, writer);
    }
}

internal class UpdateSagaRevisionFrame : SyncFrame
{
    private Variable _session = null!;
    public Variable Saga { get; }

    public UpdateSagaRevisionFrame(Variable saga)
    {
        Saga = saga;
    }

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
///     GH-7110. Saves an actor against the revision its copy was loaded or last saved at, with
///     <see cref="MartenActorDocuments.Update{T}" />
/// </summary>
internal class UpdateActorRevisionFrame : SyncFrame
{
    private readonly Variable _actor;
    private Variable? _session;

    public UpdateActorRevisionFrame(Variable actor)
    {
        _actor = actor;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment("Update the actor's document if it is still there, and still at the revision of this copy");
        writer.Write($"{typeof(MartenActorDocuments).FullNameInCode()}.{nameof(MartenActorDocuments.Update)}({_session!.Usage}, {_actor.Usage}, {LoadDocumentFrame.ExpectedSagaRevision});");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment("Update the actor's document if it is still there, and still at the revision of this copy");
        writer.WriteLine($"{typeof(MartenActorDocuments).FSharpName()}.{nameof(MartenActorDocuments.Update)}({_session!.FSharpUsage}, {_actor.FSharpUsage}, {LoadDocumentFrame.ExpectedSagaRevision})");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     GH-7110. Deletes a completed actor's document only if it is still at the revision the actor's copy was loaded or
///     last saved at
/// </summary>
internal class DeleteActorRevisionFrame : SyncFrame
{
    private readonly Variable _actor;
    private Variable? _session;

    public DeleteActorRevisionFrame(Variable actor)
    {
        _actor = actor;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment("Delete the completed actor's document if it is still at the revision of this copy");
        writer.Write($"{_session!.Usage}.{nameof(IDocumentOperations.DeleteExpectedRevision)}({_actor.Usage}, {LoadDocumentFrame.ExpectedSagaRevision} - 1);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment("Delete the completed actor's document if it is still at the revision of this copy");
        writer.WriteLine($"{_session!.FSharpUsage}.{nameof(IDocumentOperations.DeleteExpectedRevision)}({_actor.FSharpUsage}, {LoadDocumentFrame.ExpectedSagaRevision} - 1L)");
        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     GH-6035. The update for an <see cref="IRevisioned" /> document that arrived as an <c>Update&lt;T&gt;</c>
///     return value: <c>UpdateRevision(entity, entity.Version + 1)</c>, the revision after the one the document
///     carries, so a writer that got there first makes the commit fail with
///     <see cref="JasperFx.ConcurrencyException" /> instead of being overwritten. Depends on nothing the saga
///     load frame declares, unlike <see cref="UpdateSagaRevisionFrame" />.
/// </summary>
internal class UpdateEntityRevisionFrame : SyncFrame
{
    private readonly Variable _entity;
    private Variable _session = null!;

    public UpdateEntityRevisionFrame(Variable entity)
    {
        _entity = entity;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment($"{_entity.VariableType.FullNameInCode()} implements {typeof(IRevisioned).FullNameInCode()}, so update against the revision after the one the document carries");
        writer.Write($"{_session.Usage}.{nameof(IDocumentOperations.UpdateRevision)}({_entity.Usage}, {_entity.Usage}.{nameof(IRevisioned.Version)} + 1);");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6411. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment($"{_entity.VariableType.FSharpName()} implements {typeof(IRevisioned).FSharpName()}, so update against the revision after the one the document carries");
        writer.WriteLine($"{_session.FSharpUsage}.{nameof(IDocumentOperations.UpdateRevision)}({_entity.FSharpUsage}, int64 {_entity.FSharpUsage}.{nameof(IRevisioned.Version)} + 1L)");
        Next?.GenerateFSharpCode(method, writer);
    }
}
