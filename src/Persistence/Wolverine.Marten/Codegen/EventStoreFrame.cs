using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using Marten;
using Marten.Events;
// JasperFx.Events deliberately excluded — IEventStoreOperations is ambiguous
// between Marten.Events (derived, what this Wolverine.Marten adapter targets)
// and JasperFx.Events (lifted base). Pick the Marten side.

namespace Wolverine.Marten.Codegen;

internal class EventStoreFrame : SyncFrame
{
    private readonly Variable _eventStore;
    private Variable? _session;

    public EventStoreFrame()
    {
        _eventStore = Create<IEventStoreOperations>();
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine($"var {_eventStore.Usage} = {_session!.Usage}.{nameof(IDocumentSession.Events)};");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6753. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine($"let {_eventStore.Usage} = {_session!.FSharpUsage}.Events");
        Next?.GenerateFSharpCode(method, writer);
    }
}