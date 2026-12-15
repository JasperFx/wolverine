using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Wolverine.Util;

namespace Wolverine.Http.CodeGen;

internal enum ClaimOrCookie
{
    Claim,
    Cookie
}

/// <summary>
///     GH-6276. Reads one claim of the current user, or one request cookie, into an endpoint parameter. A missing value
///     keeps the parameter's default or declared default; a present value that cannot be parsed is a 400
///     <c>ProblemDetails</c>, as strict query string and header binding are from 7.0.
/// </summary>
internal class ReadClaimOrCookieFrame : AsyncFrame
{
    private readonly ClaimOrCookie _source;
    private readonly string _key;
    private readonly Type _rawType;
    private readonly bool _isNullable;
    private readonly string? _defaultValueCode;

    public ReadClaimOrCookieFrame(ClaimOrCookie source, ParameterInfo parameter, string key)
    {
        _source = source;
        _key = key;

        var valueType = parameter.ParameterType;
        _isNullable = valueType.IsNullable();
        _rawType = _isNullable ? valueType.GetInnerTypeFromNullable() : valueType;
        _defaultValueCode = DeclaredDefaultValue.CodeFor(parameter);

        var prefix = source == ClaimOrCookie.Claim ? "claim" : "cookie";
        Variable = new Variable(valueType, $"{prefix}_{parameter.Name!.SanitizeFormNameForVariable()}", this);
    }

    public Variable Variable { get; }

    private string rawValueSource()
    {
        var key = _key.ToStringLiteral();
        return _source == ClaimOrCookie.Claim
            ? $"httpContext.User?.FindFirst({key})?.Value"
            : $"httpContext.Request.Cookies[{key}]";
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_rawType != typeof(string))
        {
            throw new NotSupportedException(
                $"F# code generation does not yet support binding a parsed {_rawType.FullNameInCode()} from a claim or cookie (GH-6276); bind it as a string");
        }

        var key = _key.ToStringLiteral();
        var source = _source == ClaimOrCookie.Claim
            ? $"(match httpContext.User with | null -> null | user -> match user.FindFirst({key}) with | null -> null | claim -> claim.Value)"
            : $"httpContext.Request.Cookies.[{key}]";

        writer.WriteComment($"GH-6276: bind {Variable.Usage} from the {(_source == ClaimOrCookie.Claim ? "claim" : "cookie")} '{_key}'");
        writer.Write(_defaultValueCode == null
            ? $"let {Variable.Usage} = {source}"
            : $"let {Variable.Usage} = match {source} with | null -> {_defaultValueCode} | value -> value");

        Next?.GenerateFSharpCode(method, writer);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment($"GH-6276: bind {Variable.Usage} from the {(_source == ClaimOrCookie.Claim ? "claim" : "cookie")} '{_key}'");

        if (_rawType == typeof(string))
        {
            writer.Write(_defaultValueCode == null
                ? $"var {Variable.Usage} = {rawValueSource()};"
                : $"var {Variable.Usage} = {rawValueSource()} ?? {_defaultValueCode};");

            Next?.GenerateCode(method, writer);
            return;
        }

        var raw = $"{Variable.Usage}_raw";
        writer.Write($"string? {raw} = {rawValueSource()};");
        writer.Write($"{Variable.VariableType.FullNameInCode()} {Variable.Usage} = {_defaultValueCode ?? "default"};");

        writer.Write($"BLOCK:if (!string.IsNullOrEmpty({raw}))");
        writer.Write($"BLOCK:if ({ParsingCode.TryParse(_rawType, raw, $"var {Variable.Usage}_parsed")})");
        writer.Write($"{Variable.Usage} = {Variable.Usage}_parsed;");
        writer.FinishBlock();
        writer.Write("BLOCK:else");
        writer.Write(
            $"await {nameof(HttpHandler.WriteBindingValueParsingProblem)}(httpContext, {(_source == ClaimOrCookie.Claim ? "\"claim\"" : "\"cookie\"")}, {_key.ToStringLiteral()}, {raw}, \"{_rawType.FullNameInCode()}\").ConfigureAwait(false);");
        writer.Write(method.ToExitStatement());
        writer.FinishBlock();
        writer.FinishBlock();

        Next?.GenerateCode(method, writer);
    }
}

internal class FromClaimStrategy : IParameterStrategy
{
    public bool TryMatch(HttpChain chain, IServiceContainer container, ParameterInfo parameter, out Variable? variable)
    {
        if (!parameter.TryGetAttribute<FromClaimAttribute>(out var att))
        {
            variable = null;
            return false;
        }

        AssertCanBind(chain, parameter, "[FromClaim]");

        var frame = new ReadClaimOrCookieFrame(ClaimOrCookie.Claim, parameter, att.ClaimType);
        variable = frame.Variable;
        return true;
    }

    internal static void AssertCanBind(HttpChain chain, ParameterInfo parameter, string attribute)
    {
        var type = parameter.ParameterType;
        var raw = type.IsNullable() ? type.GetInnerTypeFromNullable() : type;
        if (raw == typeof(string) || RouteParameterStrategy.CanParse(raw)) return;

        throw new InvalidHttpBindingException(
            $"HTTP endpoint {chain.Method.HandlerType.FullNameInCode()}.{chain.Method.Method.Name} binds the parameter " +
            $"'{parameter.Name}' of type {type.FullNameInCode()} with {attribute}, but that only binds a string or a type " +
            "Wolverine can parse from a string (numbers, Guid, enums, dates, booleans and their nullable versions).");
    }
}

internal class FromCookieStrategy : IParameterStrategy
{
    public bool TryMatch(HttpChain chain, IServiceContainer container, ParameterInfo parameter, out Variable? variable)
    {
        if (!parameter.TryGetAttribute<FromCookieAttribute>(out var att))
        {
            variable = null;
            return false;
        }

        FromClaimStrategy.AssertCanBind(chain, parameter, "[FromCookie]");

        var frame = new ReadClaimOrCookieFrame(ClaimOrCookie.Cookie, parameter, att.Name ?? parameter.Name!);
        variable = frame.Variable;
        return true;
    }
}
