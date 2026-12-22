using Wolverine.Util;
using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Http.CodeGen;
using Wolverine.Http.Resources;

namespace Wolverine.Http.ContentNegotiation;

/// <summary>
/// Resource writer policy that discovers WriteResponse/WriteResponseAsync methods
/// on the handler type and generates content-negotiated response writing code.
/// </summary>
internal class ContentNegotiationWriterPolicy : IResourceWriterPolicy
{
    public static readonly string[] WriteResponseMethodNames = ["WriteResponse", "WriteResponseAsync"];

    public bool TryApply(HttpChain chain)
    {
        if (!chain.HasResourceType()) return false;

        var handlerType = chain.Method.HandlerType;
        var writers = DiscoverWriteMethods(handlerType);

        if (writers.Count == 0) return false;

        var resourceVariable = chain.ResourceVariable ?? chain.Method.Creates.First();
        resourceVariable.OverrideName(resourceVariable.Usage + "_response");

        chain.Postprocessors.Add(new ContentNegotiationWriteFrame(resourceVariable, writers, chain.ConnegMode,
            chain.MissingResponseBodyStatusCode)
        {
            // GH-6278
            Negotiate = chain.NegotiatesMediaTypes
        });

        return true;
    }

    internal static List<ContentTypeWriter> DiscoverWriteMethods(Type handlerType)
    {
        var writers = new List<ContentTypeWriter>();

        foreach (var method in handlerType.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance))
        {
            if (method.TryGetAttribute<WritesAttribute>(out var attr))
            {
                writers.Add(new ContentTypeWriter(attr!.ContentType, handlerType, method));
            }
            else if (WriteResponseMethodNames.Contains(method.Name))
            {
                // Convention-based, but needs [Writes] to specify content type
                // Without [Writes], skip — we don't know what content type to match
                continue;
            }
        }

        return writers;
    }
}

/// <summary>
/// Represents a discovered WriteResponse method with its content type binding
/// </summary>
internal class ContentTypeWriter
{
    public ContentTypeWriter(string contentType, Type handlerType, MethodInfo method)
    {
        ContentType = contentType;
        HandlerType = handlerType;
        Method = method;
        IsAsync = method.ReturnType == typeof(Task) || method.ReturnType == typeof(ValueTask);
    }

    public string ContentType { get; }
    public Type HandlerType { get; }
    public MethodInfo Method { get; }
    public bool IsAsync { get; }
}

/// <summary>
/// Frame that generates content-negotiated response writing code.
/// Checks the Accept header and dispatches to the appropriate WriteResponse method.
/// </summary>
internal class ContentNegotiationWriteFrame : AsyncFrame
{
    private readonly Variable _resourceVariable;
    private readonly List<ContentTypeWriter> _writers;
    private readonly ConnegMode _mode;
    private readonly int _missingStatusCode;
    private Variable? _httpContext;

    public ContentNegotiationWriteFrame(Variable resourceVariable, List<ContentTypeWriter> writers, ConnegMode mode,
        int missingStatusCode = 404)
    {
        _resourceVariable = resourceVariable;
        _writers = writers;
        _mode = mode;
        _missingStatusCode = missingStatusCode;
        uses.Add(resourceVariable);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _httpContext = chain.FindVariable(typeof(Microsoft.AspNetCore.Http.HttpContext));
        yield return _httpContext;
    }

    /// <summary>
    ///     GH-6278. Negotiate per RFC 9110 rather than by substring
    /// </summary>
    public bool Negotiate { get; init; }

    private void writeNegotiated(GeneratedMethod method, ISourceWriter writer)
    {
        // In Loose mode JSON is offered first, so a request that accepts anything gets what it always got
        var offered = _mode == ConnegMode.Loose
            ? _writers.Select(x => x.ContentType).Prepend("application/json").ToList()
            : _writers.Select(x => x.ContentType).ToList();

        writer.WriteComment("GH-6278: RFC 9110 content negotiation on the Accept header, 406 when nothing matches");
        writer.Write(
            $"var writerIndex = {typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.NegotiateWriter)}({_httpContext!.Usage}, {string.Join("|", offered).ToStringLiteral()});");

        var index = 0;
        if (_mode == ConnegMode.Loose)
        {
            writer.Write($"BLOCK:if (writerIndex == {index++})");
            writer.Write(
                $"await {nameof(HttpHandler.WriteJsonAsync)}({_httpContext.Usage}, {_resourceVariable.Usage}, {_missingStatusCode});");
            writer.FinishBlock();
        }

        foreach (var contentWriter in _writers)
        {
            writer.Write($"BLOCK:{(index == 0 ? "if" : "else if")} (writerIndex == {index++})");
            writer.Write($"{_httpContext.Usage}.Response.ContentType = {contentWriter.ContentType.ToStringLiteral()};");
            var call = BuildMethodCall(contentWriter);
            writer.Write(contentWriter.IsAsync ? $"await {call};" : $"{call};");
            writer.FinishBlock();
        }

        writer.Write("BLOCK:else");
        writer.Write($"{_httpContext.Usage}.Response.StatusCode = 406;");
        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (Negotiate)
        {
            writeNegotiated(method, writer);
            return;
        }

        writer.WriteComment("Content negotiation: selecting response writer based on Accept header");
        writer.Write($"var acceptHeader = {_httpContext!.Usage}.Request.Headers.Accept.ToString();");
        writer.BlankLine();

        var first = true;
        foreach (var contentWriter in _writers)
        {
            var keyword = first ? "if" : "else if";
            first = false;

            writer.Write($"BLOCK:{keyword} (acceptHeader.Contains({contentWriter.ContentType.ToStringLiteral()}))");

            // Set content type
            writer.Write($"{_httpContext.Usage}.Response.ContentType = {contentWriter.ContentType.ToStringLiteral()};");

            // Call the WriteResponse method
            var call = BuildMethodCall(contentWriter);
            if (contentWriter.IsAsync)
            {
                writer.Write($"await {call};");
            }
            else
            {
                writer.Write($"{call};");
            }

            writer.FinishBlock();
        }

        // Fallback
        if (_mode == ConnegMode.Loose)
        {
            writer.Write("BLOCK:else");
            writer.WriteComment("Fallback to JSON serialization");
            writer.Write(
                $"await {nameof(HttpHandler.WriteJsonAsync)}({_httpContext.Usage}, {_resourceVariable.Usage}, {_missingStatusCode});");
            writer.FinishBlock();
        }
        else
        {
            writer.Write("BLOCK:else");
            writer.WriteComment("Strict content negotiation: return 406 Not Acceptable");
            writer.Write($"{_httpContext.Usage}.Response.StatusCode = 406;");
            writer.FinishBlock();
        }

        Next?.GenerateCode(method, writer);
    }

    /// <summary>
    ///     GH-6893. The same dispatch as F#: an if/elif chain on the Accept header (or on the negotiated writer's index),
    ///     where every branch is complete on its own since F# has no early return
    /// </summary>
    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        // Inside a task { } body each write is awaited. When the body is instead a bare trailing Task expression
        // (AsyncMode.ReturnFromLastNode), every branch must itself be a Task
        var awaited = method.AsyncMode == AsyncMode.AsyncTask;
        var context = _httpContext!.FSharpUsage;
        var json = $"this.{nameof(HttpHandler.WriteJsonAsync)}({context}, {_resourceVariable.FSharpUsage}, {_missingStatusCode})";

        void writeJson() => writer.Write(awaited ? $"do! {json}" : json);

        void writeWith(ContentTypeWriter contentWriter)
        {
            writer.Write($"{context}.Response.ContentType <- {contentWriter.ContentType.ToStringLiteral()}");
            var call = BuildMethodCall(contentWriter, true);
            var returnType = contentWriter.Method.ReturnType;

            if (contentWriter.IsAsync)
            {
                writer.Write(awaited
                    ? $"do! {call}"
                    : returnType == typeof(ValueTask) ? $"{call}.AsTask()" : call);
                return;
            }

            writer.Write(returnType == typeof(void) ? call : $"{call} |> ignore");
            if (!awaited) writer.Write("System.Threading.Tasks.Task.CompletedTask");
        }

        void writeNotAcceptable()
        {
            writer.Write($"{context}.Response.StatusCode <- 406");
            if (!awaited) writer.Write("System.Threading.Tasks.Task.CompletedTask");
        }

        if (Negotiate)
        {
            var offered = _mode == ConnegMode.Loose
                ? _writers.Select(x => x.ContentType).Prepend("application/json").ToList()
                : _writers.Select(x => x.ContentType).ToList();

            writer.WriteComment("GH-6278: RFC 9110 content negotiation on the Accept header, 406 when nothing matches");
            writer.Write(
                $"let writerIndex = {typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.NegotiateWriter)}({context}, {string.Join("|", offered).ToStringLiteral()})");

            var index = 0;
            if (_mode == ConnegMode.Loose)
            {
                writer.Write($"BLOCK:if writerIndex = {index++} then");
                writeJson();
                writer.FinishBlock();
            }

            foreach (var contentWriter in _writers)
            {
                writer.Write($"BLOCK:{(index == 0 ? "if" : "elif")} writerIndex = {index++} then");
                writeWith(contentWriter);
                writer.FinishBlock();
            }

            writer.Write("BLOCK:else");
            writeNotAcceptable();
            writer.FinishBlock();
        }
        else
        {
            writer.WriteComment("Content negotiation: selecting response writer based on Accept header");
            writer.Write($"let acceptHeader = {context}.Request.Headers.Accept.ToString()");

            var first = true;
            foreach (var contentWriter in _writers)
            {
                writer.Write($"BLOCK:{(first ? "if" : "elif")} acceptHeader.Contains({contentWriter.ContentType.ToStringLiteral()}) then");
                first = false;
                writeWith(contentWriter);
                writer.FinishBlock();
            }

            writer.Write("BLOCK:else");
            if (_mode == ConnegMode.Loose)
            {
                writer.WriteComment("Fallback to JSON serialization");
                writeJson();
            }
            else
            {
                writer.WriteComment("Strict content negotiation: return 406 Not Acceptable");
                writeNotAcceptable();
            }

            writer.FinishBlock();
        }

        Next?.GenerateFSharpCode(method, writer);
    }

    private string BuildMethodCall(ContentTypeWriter contentWriter, bool fsharp = false)
    {
        var typeName = fsharp ? contentWriter.HandlerType.FSharpName() : contentWriter.HandlerType.FullNameInCode();
        var methodName = contentWriter.Method.Name;

        // Build parameter list from method signature
        var parameters = contentWriter.Method.GetParameters();
        var args = new List<string>();

        foreach (var param in parameters)
        {
            if (param.ParameterType == typeof(Microsoft.AspNetCore.Http.HttpContext))
            {
                args.Add(fsharp ? _httpContext!.FSharpUsage : _httpContext!.Usage);
            }
            else if (param.ParameterType.IsAssignableFrom(_resourceVariable.VariableType))
            {
                args.Add(fsharp ? _resourceVariable.FSharpUsage : _resourceVariable.Usage);
            }
            else
            {
                // For other parameters, use the variable name directly
                args.Add(param.Name!);
            }
        }

        return $"{typeName}.{methodName}({string.Join(", ", args)})";
    }
}
