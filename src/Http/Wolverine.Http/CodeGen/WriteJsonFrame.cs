using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using Wolverine.Util;

namespace Wolverine.Http.CodeGen;

public class WriteJsonFrame : AsyncFrame
{
    private readonly Variable _resourceVariable;
    private readonly int _missingStatusCode;

    public WriteJsonFrame(Variable resourceVariable, int missingStatusCode = 404)
    {
        _resourceVariable = resourceVariable;
        _missingStatusCode = missingStatusCode;
        uses.Add(resourceVariable);
    }

    /// <summary>
    ///     GH-6275. When set, a null resource is written as a 404 with a <c>ProblemDetails</c> body carrying this
    ///     message, rather than as an empty <c>missingStatusCode</c>
    /// </summary>
    public string? MissingResourceProblem { get; set; }

    private string writeCall()
    {
        return MissingResourceProblem == null
            ? $"{nameof(HttpHandler.WriteJsonAsync)}(httpContext, {_resourceVariable.Usage}, {_missingStatusCode})"
            : $"{nameof(HttpHandler.WriteJsonOrMissingProblemAsync)}(httpContext, {_resourceVariable.Usage}, {MissingResourceProblem.ToStringLiteral()})";
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Writing the response body to JSON because this was the first 'return variable' in the method signature");
        writer.Write($"await {writeCall()};");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Writing the response body to JSON because this was the first 'return variable' in the method signature");

        // WriteJsonAsync is an inherited *instance* method on HttpHandler, so it must be qualified with
        // the generated member's `this` self identifier (jasperfx#393).
        var call = $"this.{writeCall()}";
        writer.Write(method.AsyncMode == AsyncMode.AsyncTask ? $"do! {call}" : call);

        Next?.GenerateFSharpCode(method, writer);
    }
}