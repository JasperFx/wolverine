using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using Microsoft.AspNetCore.Http;

namespace Wolverine.Http.CodeGen;

public class WriteContentLength : SyncFrame
{
    private readonly Variable _stringVariable;

    public WriteContentLength(Variable stringVariable)
    {
        _stringVariable = stringVariable;
        uses.Add(_stringVariable);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"{HttpGraph.Context}.{nameof(HttpContext.Response)}.{nameof(HttpResponse.ContentLength)} = {_stringVariable.Usage}.Length;");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6893</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"{HttpGraph.Context}.{nameof(HttpContext.Response)}.{nameof(HttpResponse.ContentLength)} <- System.Nullable<int64>(int64 {_stringVariable.FSharpUsage}.Length)");
        Next?.GenerateFSharpCode(method, writer);
    }
}