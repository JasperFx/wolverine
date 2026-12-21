using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;

namespace Wolverine.Middleware;

/// <summary>
/// Continuation strategy that detects Validate/ValidateAsync methods returning
/// IEnumerable&lt;string&gt;, string[], Task&lt;string[]&gt;, or ValueTask&lt;string[]&gt;
/// and generates appropriate validation handling code.
/// </summary>
public class SimpleValidationContinuationPolicy : IContinuationStrategy
{
    /// <summary>
    /// Helper used by generated code to log validation messages and return a boolean
    /// indicating whether there are any validation failures.
    /// </summary>
    public static bool LogValidationMessages(ILogger logger, IEnumerable<string> messages)
    {
        var hasMessages = false;
        foreach (var message in messages)
        {
            hasMessages = true;
            logger.LogWarning("Validation failure: {ValidationMessage}", message);
        }

        return hasMessages;
    }

    /// <summary>
    /// Helper used by generated code to log validation messages and return a boolean
    /// indicating whether there are any validation failures.
    /// </summary>
    public static bool LogValidationMessages(ILogger logger, ValidationOutcome outcome)
    {
        var hasMessages = false;
        foreach (var validationResult in outcome)
        {
            hasMessages = true;
            logger.LogWarning("Validation failure for {key}: {ValidationMessage}", validationResult.Key, validationResult.ValidationMessage);
        }

        return hasMessages;
    }

    public bool TryFindContinuationHandler(IChain chain, MethodCall call, out Frame? frame)
    {
        // Only apply to methods named Validate or ValidateAsync, or their GH-6582 synonyms Authorize and AuthorizeAsync
        if (call.Method.Name is not ("Validate" or "ValidateAsync" or "Authorize" or "AuthorizeAsync"))
        {
            frame = null;
            return false;
        }

        var variable = FindStringEnumerableVariable(call);
        if (variable == null)
        {
            frame = null;
            return false;
        }

        frame = chain.CreateSimpleValidationFrame(variable);
        return frame != null;
    }

    internal static Variable? FindStringEnumerableVariable(MethodCall call)
    {
        foreach (var variable in call.Creates)
        {
            if (IsValidationResult(variable.VariableType))
            {
                return variable;
            }
        }

        return null;
    }

    internal static bool IsValidationResult(Type type)
    {
        if (type == typeof(IEnumerable<string>)) return true;
        if (type == typeof(string[])) return true;
        if (type == typeof(List<string>)) return true;
        if (type == typeof(ValidationOutcome)) return true;

        return false;
    }
}

/// <summary>
/// Frame that generates validation code for message handlers.
/// Logs validation messages and returns if any are found.
/// </summary>
internal class SimpleValidationHandlerFrame : SyncFrame, IMiddlewareStopFrame
{
    private readonly int _index;
    private readonly Variable _variable;
    private Variable? _logger;

    Variable IMiddlewareStopFrame.StopVariable => _variable;

    // GH-4714: numbered per CHAIN rather than from a process-wide static, so this chain's generated code
    // depends only on this chain. Index 0 keeps the bare name.
    public SimpleValidationHandlerFrame(Variable variable, int index)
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
        _logger = chain.FindVariable(typeof(ILogger));
        yield return _logger;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Check for any simple validation messages and abort if any exist");
        writer.Write(
            $"BLOCK:if ({typeof(SimpleValidationContinuationPolicy).FullNameInCode()}.{nameof(SimpleValidationContinuationPolicy.LogValidationMessages)}({_logger!.Usage}, {_variable.Usage}))");

        if (method.AsyncMode == AsyncMode.AsyncTask)
        {
            writer.Write("return;");
        }
        else
        {
            writer.Write($"return {typeof(Task).FullNameInCode()}.{nameof(Task.CompletedTask)};");
        }

        writer.FinishBlock();
        writer.BlankLine();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        // F# has no early `return`; WriteAbortGuard renders the remainder of the chain inside the
        // `else` branch so the abort path simply yields the method's result.
        writer.WriteComment("Check for any simple validation messages and abort if any exist");
        var condition =
            $"{typeof(SimpleValidationContinuationPolicy).FSharpName()}.{nameof(SimpleValidationContinuationPolicy.LogValidationMessages)}({_logger!.FSharpUsage}, {_variable.Usage})";
        FSharpEmitHelpers.WriteAbortGuard(writer, method, condition, Next);
    }
}
