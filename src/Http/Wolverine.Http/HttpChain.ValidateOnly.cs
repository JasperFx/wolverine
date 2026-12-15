using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Attributes;
using Wolverine.Middleware;
using Wolverine.Persistence.Codegen;

namespace Wolverine.Http;

public partial class HttpChain
{
    /// <summary>
    ///     GH-6283. Whether this endpoint takes validate-only requests (<c>?validateOnly=true</c>). Null follows
    ///     <see cref="WolverineHttpOptions.ValidateOnlyRequests" />. <see cref="ValidateOnlyAttribute" /> sets it for one
    ///     endpoint or class, and a <c>Configure(HttpChain)</c> method or an <see cref="IHttpPolicy" /> can set it too
    /// </summary>
    public ValidateOnlyMode? ValidateOnly { get; set; }

    /// <summary>
    ///     GH-6283. Null when this endpoint does not take part in validate-only requests. Otherwise either supported, or
    ///     refused with the reason
    /// </summary>
    internal ValidateOnlyRules? ValidateOnlyRequests { get; private set; }

    private bool _validateOnlyApplied;

    /// <summary>
    ///     GH-6283. Settle the mode after the policies have run and before the endpoint is built, so the OpenAPI
    ///     description can say whether the endpoint takes the flag
    /// </summary>
    internal void ResolveValidateOnly(WolverineHttpOptions options)
    {
        var attribute = Method.Method.GetCustomAttribute<ValidateOnlyAttribute>() ??
                        Method.HandlerType.GetCustomAttribute<ValidateOnlyAttribute>();

        var explicitlyAsked = attribute != null || ValidateOnly.HasValue;
        var mode = ValidateOnly ?? attribute?.Mode ??
            (options.ValidateOnlyRequests ? ValidateOnlyMode.On : ValidateOnlyMode.Off);

        if (mode == ValidateOnlyMode.Off) return;

        var endpoint = $"{Method.HandlerType.FullNameInCode()}.{Method.Method.Name}";
        string? refusal = null;

        if (this.RequiresDeduplication() || DeduplicatedWithResponse != null)
        {
            refusal = "it deduplicates requests, and a validate-only request would claim the deduplication id";
        }
        else if (mode != ValidateOnlyMode.IncludingBeforeMethods && findBeforeMethods().FirstOrDefault() is { } before)
        {
            refusal = $"it has the Before method {before.HandlerType.FullNameInCode()}.{before.Method.Name}, which " +
                      "Wolverine can't tell is safe to run without the request. Opt in with " +
                      "[ValidateOnly(IncludeBeforeMethods = true)] or ValidateOnlyMode.IncludingBeforeMethods if every " +
                      "Before method changes nothing";
        }

        if (refusal != null && explicitlyAsked)
        {
            throw new InvalidHttpEndpointException(
                $"HTTP endpoint {endpoint} asks for validate-only requests, but {refusal}.");
        }

        ValidateOnlyRequests = new ValidateOnlyRules(refusal);

        Metadata.Produces<ProblemDetails>(StatusCodes.Status400BadRequest, "application/problem+json");
        if (refusal == null)
        {
            Metadata.Produces(StatusCodes.Status204NoContent);
        }
    }

    /// <summary>
    ///     Before methods are found by their name or attribute, never by reading what they do. Load and Validate
    ///     methods are checks by definition, so they always run
    /// </summary>
    private IEnumerable<MethodCall> findBeforeMethods()
    {
        return Middleware.OfType<MethodCall>().Where(isBeforeMethod);
    }

    private static bool isBeforeMethod(MethodCall call)
    {
        var name = call.Method.Name;
        if (name is "Before" or "BeforeAsync") return true;

        // GH-6582: Authorize is Validate under another name, so it is a check too
        if (name is "Load" or "LoadAsync" or "Validate" or "ValidateAsync" or "Authorize" or "AuthorizeAsync") return false;

        return call.Method.HasAttribute<WolverineBeforeAttribute>();
    }

    /// <summary>
    ///     Woven in at code generation time. A refused endpoint answers the flag with a 400 before anything else runs;
    ///     a supported one checks the flag's value up front
    /// </summary>
    private void applyValidateOnlyCheck()
    {
        if (ValidateOnlyRequests is not { } rules || _validateOnlyApplied) return;
        _validateOnlyApplied = true;

        Middleware.Insert(0, new ValidateOnlyCheckFrame(rules.Refusal != null));
    }

    internal bool TakesValidateOnlyRequests => ValidateOnlyRequests is { Refusal: null };
}

internal record ValidateOnlyRules(string? Refusal);

/// <summary>
///     GH-6283. First in the generated method: answer a bad <c>validateOnly</c> value, or a validate-only request to an
///     endpoint that refuses them, with a 400
/// </summary>
internal class ValidateOnlyCheckFrame : AsyncFrame
{
    private readonly bool _refused;
    private Variable? _context;

    public ValidateOnlyCheckFrame(bool refused)
    {
        _refused = refused;
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(HttpContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var type = typeof(ValidateOnlyRequest).FullNameInCode();
        var refused = _refused ? "true" : "false";

        writer.WriteComment("GH-6283: refuse a bad validateOnly value, or validate-only on an endpoint that can't take it");
        writer.Write(
            $"BLOCK:if (!(await {type}.{nameof(ValidateOnlyRequest.CheckAsync)}({_context!.Usage}, {refused}).ConfigureAwait(false)))");
        writer.Write("return;");
        writer.FinishBlock();
        writer.BlankLine();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var type = typeof(ValidateOnlyRequest).FSharpName();
        var refused = _refused ? "true" : "false";

        writer.WriteComment("GH-6283: refuse a bad validateOnly value, or validate-only on an endpoint that can't take it");
        writer.Write($"let! validateOnlyAccepted = {type}.{nameof(ValidateOnlyRequest.CheckAsync)}({_context!.FSharpUsage}, {refused})");
        writer.Write("BLOCK:if not validateOnlyAccepted then");
        writer.Write("return ()");
        writer.FinishBlock();
        writer.BlankLine();

        Next?.GenerateFSharpCode(method, writer);
    }
}

/// <summary>
///     GH-6283. Just ahead of the endpoint method: a validate-only request stops here with an empty 204, so the endpoint
///     method, the commit and the outbox flush never run
/// </summary>
internal class ValidateOnlyStopFrame : SyncFrame
{
    private Variable? _context;

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _context = chain.FindVariable(typeof(HttpContext));
        yield return _context;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6283: a validate-only request stops here, before the endpoint runs");
        writer.Write(
            $"BLOCK:if ({typeof(ValidateOnlyRequest).FullNameInCode()}.{nameof(ValidateOnlyRequest.IsRequested)}({_context!.Usage}))");
        writer.Write($"{_context.Usage}.{nameof(HttpContext.Response)}.{nameof(HttpResponse.StatusCode)} = 204;");
        writer.Write(method.AsyncMode == AsyncMode.AsyncTask ? "return;" : $"return {typeof(Task).FullNameInCode()}.{nameof(Task.CompletedTask)};");
        writer.FinishBlock();
        writer.BlankLine();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("GH-6283: a validate-only request stops here, before the endpoint runs");
        writer.Write(
            $"BLOCK:if {typeof(ValidateOnlyRequest).FSharpName()}.{nameof(ValidateOnlyRequest.IsRequested)}({_context!.FSharpUsage}) then");
        writer.Write($"{_context.FSharpUsage}.{nameof(HttpContext.Response)}.{nameof(HttpResponse.StatusCode)} <- 204");
        writer.Write("return ()");
        writer.FinishBlock();
        writer.BlankLine();

        Next?.GenerateFSharpCode(method, writer);
    }
}
