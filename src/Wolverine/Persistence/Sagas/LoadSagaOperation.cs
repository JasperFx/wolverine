using System.Diagnostics.CodeAnalysis;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;

namespace Wolverine.Persistence.Sagas;

public class LoadSagaOperation : AsyncFrame
{
    private readonly Type _sagaType;
    private readonly Variable _sagaId;
    private Variable _storage = null!;
    private Variable _cancellation = null!;

    public LoadSagaOperation(Type sagaType, Variable sagaId)
    {
        _sagaType = sagaType;
        _sagaId = sagaId;
        
        uses.Add(sagaId);
        
        Saga = new Variable(sagaType, this);
    }

    public Variable Saga { get; }

    // ISagaStorage<,> closed over (sagaIdType, sagaType) at codegen time. Same
    // Dynamic-mode rationale as the saga frame providers (chunk P) — AOT-clean
    // apps run pre-generated frames in TypeLoadMode.Static.
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "ISagaStorage<,> closed over runtime saga types during Dynamic codegen; AOT consumers register saga types explicitly. See AOT guide.")]
    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _storage = chain.FindVariable(typeof(ISagaStorage<,>).MakeGenericType(_sagaId.VariableType, _sagaType));
        yield return _storage;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;

        if (InMemoryActor)
        {
            _context = chain.FindVariable(typeof(Wolverine.Runtime.MessageContext));
            yield return _context;
        }
    }

    /// <summary>
    ///     GH-6255. Resolve an actor: the copy its slot keeps in memory, or else the one in storage
    /// </summary>
    public bool InMemoryActor { get; set; }

    private Variable? _context;

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (InMemoryActor)
        {
            writer.WriteComment("The actor's copy kept in memory by its slot, or else the one in storage");
            writer.WriteLine(
                $"var {Saga.Usage} = {typeof(Wolverine.Actors.ActorMemory).FullNameInCode()}.{nameof(Wolverine.Actors.ActorMemory.TakeInMemory)}<{_sagaType.FullNameInCode()}>({_context!.Usage}) ?? await {_storage.Usage}.LoadAsync({_sagaId.Usage}, {_cancellation.Usage});");
        }
        else
        {
            writer.WriteLine($"var {Saga.Usage} = await {_storage.Usage}.LoadAsync({_sagaId.Usage}, {_cancellation.Usage});");
        }

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6753. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (InMemoryActor)
        {
            // F# has no `??`: take the in-memory copy, and only go to storage when there is none
            writer.WriteComment("The actor's copy kept in memory by its slot, or else the one in storage");
            writer.WriteLine(
                $"let {Saga.Usage}_inMemory = {typeof(Wolverine.Actors.ActorMemory).FSharpName()}.{nameof(Wolverine.Actors.ActorMemory.TakeInMemory)}<{_sagaType.FSharpName()}>({_context!.FSharpUsage})");
            writer.WriteLine(
                $"let! {Saga.Usage} = if isNull (box {Saga.Usage}_inMemory) then {_storage.FSharpUsage}.LoadAsync({_sagaId.FSharpUsage}, {_cancellation.FSharpUsage}) else {typeof(Task).FSharpName()}.FromResult({Saga.Usage}_inMemory)");
        }
        else
        {
            writer.WriteLine($"let! {Saga.Usage} = {_storage.FSharpUsage}.LoadAsync({_sagaId.FSharpUsage}, {_cancellation.FSharpUsage})");
        }

        Next?.GenerateFSharpCode(method, writer);
    }
}