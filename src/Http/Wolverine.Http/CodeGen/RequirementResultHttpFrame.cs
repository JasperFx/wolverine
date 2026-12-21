using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Configuration;
using Wolverine.Middleware;

namespace Wolverine.Http.CodeGen;

/// <summary>
/// Frame that generates validation code for HTTP endpoints using RequirementResult.
/// Creates a ProblemDetails with status 400 and writes it to the response if Branch == Stop.
/// If Messages are empty, uses ProblemDetails.Detail = "Invalid Request".
/// </summary>
internal class RequirementResultHttpFrame : AsyncFrame, IMiddlewareStopFrame
{
    private readonly int _index;
    private readonly Variable _variable;
    private Variable? _context;

    Variable IMiddlewareStopFrame.StopVariable => _variable;

    // GH-4714: numbered per CHAIN rather than from a process-wide static, so this chain's generated code
    // depends only on this chain. Index 0 keeps the bare name.
    public RequirementResultHttpFrame(Variable variable, int index)
    {
        _variable = variable;
        _index = index;

        if (index > 0)
        {
            _variable.OverrideName(_variable.Usage + index);
        }

        uses.Add(_variable);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(HttpContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Check RequirementResult and abort with ProblemDetails if Branch == Stop");
        writer.Write(
            $"BLOCK:if ({_variable.Usage}.{nameof(RequirementResult.Branch)} == {typeof(HandlerContinuation).FullNameInCode()}.{nameof(HandlerContinuation.Stop)})");
        writer.Write(
            $"var problemDetails{_index} = new {typeof(ProblemDetails).FullNameInCode()}();");
        writer.Write(
            $"problemDetails{_index}.{nameof(ProblemDetails.Status)} = 400;");
        writer.Write(
            $"problemDetails{_index}.{nameof(ProblemDetails.Title)} = \"Validation failed\";");
        writer.Write(
            $"BLOCK:if ({_variable.Usage}.{nameof(RequirementResult.Messages)}.Length > 0)");
        writer.Write(
            $"problemDetails{_index}.{nameof(ProblemDetails.Extensions)}[\"errors\"] = {_variable.Usage}.{nameof(RequirementResult.Messages)};");
        writer.FinishBlock();
        writer.Write("BLOCK:else");
        writer.Write(
            $"problemDetails{_index}.{nameof(ProblemDetails.Detail)} = \"Invalid Request\";");
        writer.FinishBlock();
        writer.Write(
            $"await {nameof(HttpHandler.WriteProblems)}(problemDetails{_index}, {_context!.Usage}).ConfigureAwait(false);");
        writer.Write("return;");
        writer.FinishBlock();
        writer.BlankLine();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        // GH-6753
        writer.WriteComment("Check RequirementResult and abort with ProblemDetails if Branch == Stop");
        var problems = $"problemDetails{_index}";
        var condition =
            $"{_variable.FSharpUsage}.{nameof(RequirementResult.Branch)} = {typeof(HandlerContinuation).FSharpName()}.{nameof(HandlerContinuation.Stop)}";

        FSharpEmitHelpers.WriteAbortGuardAfter(writer, method, condition,
        [
            $"let {problems} = {typeof(ProblemDetails).FSharpName()}()",
            $"{problems}.{nameof(ProblemDetails.Status)} <- System.Nullable<int>(400)",
            $"{problems}.{nameof(ProblemDetails.Title)} <- \"Validation failed\"",
            $"if {_variable.FSharpUsage}.{nameof(RequirementResult.Messages)}.Length > 0 then {problems}.{nameof(ProblemDetails.Extensions)}.[\"errors\"] <- box {_variable.FSharpUsage}.{nameof(RequirementResult.Messages)} else {problems}.{nameof(ProblemDetails.Detail)} <- \"Invalid Request\"",
            $"do! {typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.WriteProblems)}({problems}, {_context!.FSharpUsage})"
        ], Next);
    }
}
