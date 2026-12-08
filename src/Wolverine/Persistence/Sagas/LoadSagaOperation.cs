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
                $"var {Saga.Usage} = {typeof(Wolverine.Actors.ActorExecution).FullNameInCode()}.{nameof(Wolverine.Actors.ActorExecution.TakeInMemory)}<{_sagaType.FullNameInCode()}>({_context!.Usage}) ?? await {_storage.Usage}.LoadAsync({_sagaId.Usage}, {_cancellation.Usage});");
        }
        else
        {
            writer.WriteLine($"var {Saga.Usage} = await {_storage.Usage}.LoadAsync({_sagaId.Usage}, {_cancellation.Usage});");
        }

        Next?.GenerateCode(method, writer);
    }
}