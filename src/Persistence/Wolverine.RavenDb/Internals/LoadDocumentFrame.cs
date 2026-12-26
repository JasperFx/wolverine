using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Raven.Client.Documents.Session;

namespace Wolverine.RavenDb.Internals;

internal class LoadDocumentFrame : AsyncFrame
{
    public const string ExpectedSagaRevision = "expectedSagaRevision";
    
    private readonly Variable _sagaId;
    private Variable? _cancellation;
    private Variable? _session;

    public LoadDocumentFrame(Type sagaType, Variable sagaId)
    {
        _sagaId = sagaId;

        Saga = new Variable(sagaType, this);
    }


    public Variable Saga { get; }

    /// <summary>
    ///     GH-6952. Resolve an actor: the copy its slot keeps in memory, entered into the session at the change vector it
    ///     was last saved at, or else the stored document
    /// </summary>
    public bool InMemoryActor { get; init; }

    private Variable? _context;

    // GH-6572. An [Entity] document is loaded by this frame as well as a saga, so the comment says which
    private string loadComment => Saga.VariableType.CanBeCastTo<Saga>()
        ? "Try to load the existing saga document"
        : "Try to load the entity document";

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IAsyncDocumentSession));
        yield return _session;

        _cancellation = chain.FindVariable(typeof(CancellationToken));
        yield return _cancellation;

        if (InMemoryActor)
        {
            _context = chain.FindVariable(typeof(Wolverine.Runtime.MessageContext));
            yield return _context;
        }
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        var load =
            $"await {_session!.Usage}.LoadAsync<{Saga.VariableType.FullNameInCode()}>({_sagaId.Usage}, {_cancellation!.Usage}).ConfigureAwait(false)";

        if (InMemoryActor)
        {
            writer.WriteComment("The actor's copy kept in memory by its slot, or else the stored document");
            writer.Write(
                $"var {Saga.Usage} = await {typeof(RavenDbActorMemory).FullNameInCode()}.{nameof(RavenDbActorMemory.TakeInMemoryAsync)}<{Saga.VariableType.FullNameInCode()}>({_context!.Usage}, {_session.Usage}, {_sagaId.Usage}, {_cancellation.Usage}).ConfigureAwait(false) ?? {load};");
        }
        else
        {
            writer.WriteComment(loadComment);
            writer.Write($"var {Saga.Usage} = {load};");
        }

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6841. The F# form: <c>let! saga = session.LoadAsync&lt;T&gt;(id, token)</c></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        var load =
            $"{_session!.FSharpUsage}.LoadAsync<{Saga.VariableType.FSharpName()}>({_sagaId.FSharpUsage}, {_cancellation!.FSharpUsage})";

        if (InMemoryActor)
        {
            var inMemory = $"{Saga.Usage}_inMemory";
            writer.WriteComment("The actor's copy kept in memory by its slot, or else the stored document");
            writer.WriteLine(
                $"let! {inMemory} = {typeof(RavenDbActorMemory).FSharpName()}.{nameof(RavenDbActorMemory.TakeInMemoryAsync)}<{Saga.VariableType.FSharpName()}>({_context!.FSharpUsage}, {_session.FSharpUsage}, {_sagaId.FSharpUsage}, {_cancellation.FSharpUsage})");
            writer.WriteLine(
                $"let! {Saga.Usage} = if isNull (box {inMemory}) then {load} else System.Threading.Tasks.Task.FromResult<{Saga.VariableType.FSharpName()}>({inMemory})");
        }
        else
        {
            writer.WriteComment(loadComment);
            writer.Write($"let! {Saga.Usage} = {load}");
        }

        Next?.GenerateFSharpCode(method, writer);
    }
}