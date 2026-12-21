using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Configuration;
using Wolverine.Middleware;

namespace Wolverine.Http.CodeGen;

public static class SimpleValidationHttpFrameHelpers
{
    public static bool HasErrors(IEnumerable<string> validationMessages)
    {
        return validationMessages.Any();
    }

    public static ProblemDetails CreateProblemDetails(IEnumerable<string> validationMessages)
    {
        return new()
        {
            Status = 400,
            Title = "Validation failed",
            Extensions =
            {
                ["errors"] = validationMessages.ToArray()
            }
        };
    }

    public static bool HasErrors(ValidationOutcome outcome)
    {
        return !outcome.IsValid();
    }

    public static ProblemDetails CreateProblemDetails(ValidationOutcome outcome)
    {
        var errors = outcome
            .Select(x => x.Key)
            .Distinct()
            .ToDictionary(
                x => x,
                x => outcome
                    .Where(r => r.Key == x)
                    .Select(r => r.ValidationMessage)
                    .ToArray());
        return new ValidationProblemDetails(errors)
        {
            Title = "Validation failed",
        };
    }
}

/// <summary>
/// Frame that generates validation code for HTTP endpoints.
/// Creates a ProblemDetails with status 400 and writes it to the response if validation messages exist.
/// </summary>
internal class SimpleValidationHttpFrame : AsyncFrame, IMiddlewareStopFrame
{
    private readonly int _index;
    private readonly Variable _variable;
    private Variable? _context;

    Variable IMiddlewareStopFrame.StopVariable => _variable;

    // GH-4714: numbered per CHAIN rather than from a process-wide static, so this chain's generated code
    // depends only on this chain. Index 0 keeps the bare name.
    public SimpleValidationHttpFrame(Variable variable, int index)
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
        writer.WriteComment("Check for any simple validation messages and abort with ProblemDetails if any exist");
        
        writer.Write(
            $"BLOCK:if ({typeof(SimpleValidationHttpFrameHelpers).FullNameInCode()}.{nameof(SimpleValidationHttpFrameHelpers.HasErrors)}({_variable.Usage}))");
        writer.Write(
            $"var problemDetails{_index} = {typeof(SimpleValidationHttpFrameHelpers).FullNameInCode()}.{nameof(SimpleValidationHttpFrameHelpers.CreateProblemDetails)}({_variable.Usage});");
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
        writer.WriteComment("Check for any simple validation messages and abort with ProblemDetails if any exist");
        var helpers = typeof(SimpleValidationHttpFrameHelpers).FSharpName();
        var condition = $"{helpers}.{nameof(SimpleValidationHttpFrameHelpers.HasErrors)}({_variable.FSharpUsage})";

        FSharpEmitHelpers.WriteAbortGuardAfter(writer, method, condition,
        [
            $"let problemDetails{_index} = {helpers}.{nameof(SimpleValidationHttpFrameHelpers.CreateProblemDetails)}({_variable.FSharpUsage})",
            $"do! {typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.WriteProblems)}(problemDetails{_index}, {_context!.FSharpUsage})"
        ], Next);
    }
}
