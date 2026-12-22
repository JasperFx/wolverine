using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Polecat;

namespace Wolverine.Polecat.Codegen;

/// <summary>
///     Exposes Polecat's raw <c>IQueryable&lt;T&gt;</c> for a
///     <see cref="Wolverine.Persistence.QueryableAttribute" /> parameter.
/// </summary>
internal class QueryableFrame : SyncFrame
{
    private readonly Type _elementType;
    private Variable? _source;

    public QueryableFrame(Type elementType)
    {
        _elementType = elementType;
        Result = new Variable(typeof(IQueryable<>).MakeGenericType(elementType), $"queryable_{elementType.Name}",
            this);
    }

    public Variable Result { get; }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment($"The raw Polecat IQueryable for {_elementType.NameInCode()}");
        writer.Write(
            $"{Result.VariableType.FullNameInCode()} {Result.Usage} = {_source!.Usage}.{nameof(IQuerySession.Query)}<{_elementType.FullNameInCode()}>();");

        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6753. The F# form, upcast from Polecat's own queryable type</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var queryableType = Result.VariableType.FSharpName();

        writer.WriteComment($"The raw Polecat IQueryable for {_elementType.NameInCode()}");
        writer.Write(
            $"let {Result.Usage} : {queryableType} = {_source!.FSharpUsage}.Query<{_elementType.FSharpName()}>() :> {queryableType}");

        Next?.GenerateFSharpCode(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _source = chain.FindVariable(typeof(IDocumentSession));
        yield return _source;
    }
}
