using System.IO.Pipelines;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http.CodeGen;

/// <summary>
///     GH-6274. Binds the raw request body to a <see cref="RawBodyAttribute" /> parameter of type string, byte[],
///     ReadOnlyMemory&lt;byte&gt;, Stream or PipeReader, and to a <c>[FromBody]</c> Stream or PipeReader parameter.
/// </summary>
/// <remarks>
///     <c>[FromBody]</c> is deliberately NOT honoured for string, byte[] or ReadOnlyMemory&lt;byte&gt;: those bind
///     from the query string or the JSON body today, and an existing endpoint keeps that meaning. A <c>[FromBody]</c>
///     Stream or PipeReader could never be bound before (neither is a JSON body nor a service), so nothing changes
///     for an endpoint that works today.
/// </remarks>
internal class RawBodyStrategy : IParameterStrategy
{
    internal static readonly Type[] SupportedTypes =
        [typeof(string), typeof(byte[]), typeof(ReadOnlyMemory<byte>), typeof(Stream), typeof(PipeReader)];

    public bool TryMatch(HttpChain chain, IServiceContainer container, ParameterInfo parameter, out Variable? variable)
    {
        variable = null;

        var type = parameter.ParameterType;
        if (parameter.HasAttribute<RawBodyAttribute>())
        {
            if (!SupportedTypes.Contains(type))
            {
                throw new InvalidHttpBindingException(
                    $"Parameter '{parameter.Name}' of HTTP endpoint {chain.Method.HandlerType.FullNameInCode()}.{chain.Method.Method.Name} " +
                    $"is marked [RawBody], but its type {type.FullNameInCode()} cannot hold a raw request body. Use one of " +
                    "string, byte[], ReadOnlyMemory<byte>, Stream or PipeReader.");
            }
        }
        else if (!(parameter.HasAttribute<FromBodyAttribute>() && IsStreamed(type)))
        {
            return false;
        }

        // The body can be read once, so middleware and the endpoint share one binding
        if (chain.RawBodyVariable != null)
        {
            if (chain.RawBodyVariable.VariableType != type)
            {
                throw new InvalidHttpBindingException(
                    $"HTTP endpoint {chain.Method.HandlerType.FullNameInCode()}.{chain.Method.Method.Name} binds the raw request " +
                    $"body as both {chain.RawBodyVariable.VariableType.FullNameInCode()} and {type.FullNameInCode()}. Bind it once.");
            }

            variable = chain.RawBodyVariable;
            return true;
        }

        if (type == typeof(Stream))
        {
            variable = new Variable(type, $"httpContext.{nameof(HttpContext.Request)}.{nameof(HttpRequest.Body)}");
        }
        else if (type == typeof(PipeReader))
        {
            variable = new Variable(type, $"httpContext.{nameof(HttpContext.Request)}.{nameof(HttpRequest.BodyReader)}");
        }
        else
        {
            var frame = new ReadRawBody(parameter);
            chain.Middleware.Add(frame);
            variable = frame.Variable;
        }

        chain.RawBodyVariable = variable;
        return true;
    }

    internal static bool IsStreamed(Type type) => type == typeof(Stream) || type == typeof(PipeReader);
}

/// <summary>
///     GH-6274. Reads the whole request body into a string, byte[] or ReadOnlyMemory&lt;byte&gt;. When the endpoint
///     also deserializes a JSON body, <see cref="Rewind" /> buffers the request and rewinds it after the read.
/// </summary>
internal class ReadRawBody : AsyncFrame
{
    private Variable? _httpContext;

    public ReadRawBody(ParameterInfo parameter)
    {
        Variable = new Variable(parameter.ParameterType, parameter.Name!, this);
    }

    public Variable Variable { get; }

    /// <summary>
    ///     Buffer the request and rewind it after the read, so a later read of the body sees every byte. Set at
    ///     code generation time by <see cref="HttpChain" /> when the endpoint also has a JSON request body.
    /// </summary>
    public bool Rewind { get; set; }

    private string helperName =>
        Variable.VariableType == typeof(string) ? nameof(HttpHandler.ReadRawBodyTextAsync)
        : Variable.VariableType == typeof(byte[]) ? nameof(HttpHandler.ReadRawBodyBytesAsync)
        : nameof(HttpHandler.ReadRawBodyMemoryAsync);

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        _httpContext = chain.FindVariable(typeof(HttpContext));
        yield return _httpContext;
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment(Rewind
            ? "GH-6274: read the raw request body, buffered and rewound for the JSON read that follows"
            : "GH-6274: read the raw request body");
        writer.Write(
            $"var {Variable.Usage} = await {typeof(HttpHandler).FullNameInCode()}.{helperName}({_httpContext!.Usage}, {(Rewind ? "true" : "false")}).ConfigureAwait(false);");
        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment(Rewind
            ? "GH-6274: read the raw request body, buffered and rewound for the JSON read that follows"
            : "GH-6274: read the raw request body");
        writer.Write(
            $"let! {Variable.Usage} = {typeof(HttpHandler).FSharpName()}.{helperName}({_httpContext!.FSharpUsage}, {(Rewind ? "true" : "false")})");
        Next?.GenerateFSharpCode(method, writer);
    }
}
