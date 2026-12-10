using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Marten;

namespace Wolverine.Marten.Persistence.Sagas;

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
        // The explicit type argument picks Delete<T>(T entity) over Delete<T>(object id), which F# can't choose between
        writer.WriteLine($"{_session!.FSharpUsage}.{_methodName}<{_saga.VariableType.FSharpName()}>({_saga.FSharpUsage})");
        Next?.GenerateFSharpCode(method, writer);
    }
}