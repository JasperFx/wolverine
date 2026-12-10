using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Polecat;

namespace Wolverine.Polecat.Persistence.Sagas;

internal class DocumentSessionOperationFrame : SyncFrame
{
    private readonly string _methodName;
    private readonly Variable _saga;
    private Variable? _session;

    public DocumentSessionOperationFrame(Variable saga, string methodName)
    {
        _saga = saga;
        _methodName = methodName;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _session = chain.FindVariable(typeof(IDocumentSession));
        yield return _session;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment("Register the document operation with the current session");
        writer.Write($"{_session!.Usage}.{_methodName}({_saga.Usage});");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6411. The F# form of <see cref="GenerateCode" /></summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteLine("");
        writer.WriteComment("Register the document operation with the current session");
        // An explicit type argument, as on Marten, so F# never has to choose between a document and an id overload
        writer.WriteLine($"{_session!.FSharpUsage}.{_methodName}<{_saga.VariableType.FSharpName()}>({_saga.FSharpUsage})");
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
        writer.WriteLine($"{_session.FSharpUsage}.{nameof(IDocumentOperations.UpdateRevision)}({_entity.FSharpUsage}, {_entity.FSharpUsage}.{nameof(IRevisioned.Version)} + 1)");
        Next?.GenerateFSharpCode(method, writer);
    }
}
