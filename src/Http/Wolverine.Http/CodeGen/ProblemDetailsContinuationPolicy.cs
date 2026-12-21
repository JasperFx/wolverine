using System.Reflection;
using System.Text.Json;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Wolverine.Attributes;
using Wolverine.Configuration;
using Wolverine.Middleware;

namespace Wolverine.Http.CodeGen;

internal class ProblemDetailsFromMiddleware : IHttpPolicy
{
    public void Apply(IReadOnlyList<HttpChain> chains, GenerationRules rules, IServiceContainer container)
    {
        foreach (var chain in chains)
        {
            foreach (var methodCall in chain.Middleware.OfType<MethodCall>().ToArray())
            {
                foreach (var details in methodCall.Creates.Where(x => x.VariableType == typeof(ProblemDetails) && !x.Properties.ContainsKey("checked")))
                {
                    var index = chain.Middleware.IndexOf(methodCall);
                    chain.Middleware.Insert(index + 1, new MaybeEndWithProblemDetailsFrame(details)
                    {
                        DefaultStatusCode = HttpChain.DefaultProblemStatusFor(methodCall.Method)
                    });
                    details.Properties["checked"] = true;
                }
            }
        }
    }
}

public class ProblemDetailsContinuationPolicy : IContinuationStrategy
{
    public static void WriteProblems(ILogger logger, ProblemDetails details)
    {
        // Diagnostic-only logging dump; switched from Newtonsoft.Json's
        // JsonConvert.SerializeObject to System.Text.Json in 6.0 alongside
        // the Newtonsoft.Json extraction (#2742 / WolverineFx.Http.Newtonsoft).
        // ProblemDetails round-trips cleanly through STJ; no observable change.
        var json = JsonSerializer.Serialize(details);
        logger.LogInformation("Found problems with this message: {Problems}", json);
    }
    
    public bool TryFindContinuationHandler(IChain chain, MethodCall call, out Frame? frame)
    {
        var details = call.Creates.FirstOrDefault(x => x.VariableType == typeof(ProblemDetails));


        if (details != null && !details.Properties.ContainsKey("checked"))
        {
            if (chain.Middleware.OfType<IMaybeEndWithProblemDetails>().Any(x => ReferenceEquals(x.Details, details)))
            {
                frame = null;
                return false;
            }
            
            details.Properties["checked"] = true;
            if (chain is HttpChain)
            {
                // GH-6751. An OnException method keeps ASP.NET Core's 500 for a ProblemDetails without a status
                frame = new MaybeEndWithProblemDetailsFrame(details)
                {
                    DefaultStatusCode = isOnException(call.Method) ? null : HttpChain.DefaultProblemStatusFor(call.Method)
                };
            }
            else
            {
                frame = new MaybeEndHandlerWithProblemDetailsFrame(details);
            }
            
            return true;
        }

        frame = null;
        return false;
    }

    private static bool isOnException(MethodInfo method)
    {
        return MiddlewarePolicy.OnExceptionMethodNames.Contains(method.Name) ||
               method.HasAttribute<WolverineOnExceptionAttribute>();
    }
}

internal interface IMaybeEndWithProblemDetails
{
    Variable Details { get; }
}

/// <summary>
/// Used to potentially stop the execution of an Http request
/// based on whether the IResult is a WolverineContinue or something else
/// </summary>
internal class MaybeEndWithProblemDetailsFrame : AsyncFrame, IMaybeEndWithProblemDetails, IMiddlewareStopFrame
{
    Variable IMiddlewareStopFrame.StopVariable => Details;

    private Variable? _context;

    public MaybeEndWithProblemDetailsFrame(Variable details)
    {
        uses.Add(details);
        Details = details;
    }

    public Variable Details { get; }

    /// <summary>
    ///     GH-6751. The status a ProblemDetails without one is written with. Null keeps ASP.NET Core's 500
    /// </summary>
    public int? DefaultStatusCode { get; init; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(HttpContext));
        yield return _context;
    }
    
    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Evaluate whether the processing should stop if there are any problems");
        writer.Write($"BLOCK:if (!(ReferenceEquals({Details.Usage}, {typeof(WolverineContinue).FullNameInCode()}.{nameof(WolverineContinue.NoProblems)})))");
        writer.Write(DefaultStatusCode.HasValue
            ? $"await {nameof(HttpHandler.WriteProblems)}({Details.Usage}, {_context!.Usage}, {DefaultStatusCode.Value}).ConfigureAwait(false);"
            : $"await {nameof(HttpHandler.WriteProblems)}({Details.Usage}, {_context!.Usage}).ConfigureAwait(false);");
        writer.Write("return;");
        writer.FinishBlock();
        writer.BlankLine();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        // GH-6753. WriteProblems is a static helper on HttpHandler, so it is qualified by type
        writer.WriteComment("Evaluate whether the processing should stop if there are any problems");
        var write = DefaultStatusCode.HasValue
            ? $"do! {typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.WriteProblems)}({Details.FSharpUsage}, {_context!.FSharpUsage}, {DefaultStatusCode.Value})"
            : $"do! {typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.WriteProblems)}({Details.FSharpUsage}, {_context!.FSharpUsage})";

        FSharpEmitHelpers.WriteAbortGuardAfter(writer, method, ProblemDetailsFSharp.HasProblems(Details), [write], Next);
    }
}

internal static class ProblemDetailsFSharp
{
    // WolverineContinue.NoProblems is the "keep going" sentinel, compared by reference just as the C# does
    public static string HasProblems(Variable details) =>
        $"not (obj.ReferenceEquals({details.FSharpUsage}, {typeof(WolverineContinue).FSharpName()}.{nameof(WolverineContinue.NoProblems)}))";
}

/// <summary>
/// Used to potentially stop the execution of an Http request
/// based on whether the IResult is a WolverineContinue or something else
/// </summary>
public class MaybeEndHandlerWithProblemDetailsFrame : AsyncFrame, IMaybeEndWithProblemDetails, IMiddlewareStopFrame
{
    Variable IMiddlewareStopFrame.StopVariable => Details;

    private Variable? _logger;

    public MaybeEndHandlerWithProblemDetailsFrame(Variable details)
    {
        uses.Add(details);
        Details = details;
    }

    public Variable Details { get; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _logger = chain.FindVariable(typeof(ILogger));
        yield return _logger;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Evaluate whether the processing should stop if there are any problems");
        writer.Write($"BLOCK:if (!(ReferenceEquals({Details.Usage}, {typeof(WolverineContinue).FullNameInCode()}.{nameof(WolverineContinue.NoProblems)})))");
        writer.Write($"{typeof(ProblemDetailsContinuationPolicy).FullNameInCode()}.{nameof(ProblemDetailsContinuationPolicy.WriteProblems)}({_logger!.Usage}, {Details.Usage});");
        writer.Write("return;");
        writer.FinishBlock();
        writer.BlankLine();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        // GH-6753. A message handler logs the problems and stops; there is no response to write
        writer.WriteComment("Evaluate whether the processing should stop if there are any problems");
        var log =
            $"{typeof(ProblemDetailsContinuationPolicy).FSharpName()}.{nameof(ProblemDetailsContinuationPolicy.WriteProblems)}({_logger!.FSharpUsage}, {Details.FSharpUsage})";

        FSharpEmitHelpers.WriteAbortGuardAfter(writer, method, ProblemDetailsFSharp.HasProblems(Details), [log], Next);
    }
}