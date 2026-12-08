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

    public void EnlistInBatchQuery(Variable batchQuery)
    {
        _batchQuery = batchQuery;
        _batchQueryItem = new Variable(typeof(Task<>).MakeGenericType(Saga.VariableType), Saga.Usage + "_BatchItem",
            this);
    }


    public Variable Saga { get; }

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
                $"var {Saga.Usage} = {typeof(Wolverine.Actors.ActorExecution).FullNameInCode()}.{nameof(Wolverine.Actors.ActorExecution.TakeInMemory)}<{Saga.VariableType.FullNameInCode()}>({_context!.Usage}) ?? await {_session!.Usage}.LoadAsync<{Saga.VariableType.FullNameInCode()}>({_sagaId.Usage}, {_cancellation!.Usage}).ConfigureAwait(false);");
        }
        else if (_batchQueryItem == null)
        {
            writer.WriteComment("Try to load the existing saga document");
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
}
