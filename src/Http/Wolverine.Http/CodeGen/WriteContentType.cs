using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using Microsoft.AspNetCore.Http;
using Wolverine.Util;

namespace Wolverine.Http.CodeGen;

public class WriteContentType : SyncFrame
{
    private readonly string _contentType;

    public WriteContentType(string contentType)
    {
        _contentType = contentType;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"{HttpGraph.Context}.{nameof(HttpContext.Response)}.{nameof(HttpResponse.ContentType)} = {_contentType.ToStringLiteral()};");
        Next?.GenerateCode(method, writer);
    }

    /// <summary>GH-6893</summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(
            $"{HttpGraph.Context}.{nameof(HttpContext.Response)}.{nameof(HttpResponse.ContentType)} <- {_contentType.ToStringLiteral()}");
        Next?.GenerateFSharpCode(method, writer);
    }
}