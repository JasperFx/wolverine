using Wolverine.Configuration;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Util;

namespace Wolverine.Http.CodeGen;

/// <summary>
///     GH-6276. Binds a parameter whose type has the static <c>BindAsync(HttpContext)</c> or
///     <c>BindAsync(HttpContext, ParameterInfo)</c> method that ASP.NET Core Minimal API honours. Only active when
///     <see cref="WolverineHttpOptions.UseBindAsyncForParameters" /> is on, because a type with such a method may
///     already bind some other way (a JSON body, most likely) in an existing application.
/// </summary>
internal class BindAsyncStrategy : IParameterStrategy
{
    public bool TryMatch(HttpChain chain, IServiceContainer container, ParameterInfo parameter, out Variable? variable)
    {
        variable = null;

        if (!chain.UsesBindAsyncForParameters) return false;

        // An explicit source always wins over the convention, as in Minimal API
        var attributes = parameter.GetCustomAttributes(true);
        if (attributes.Any(x => x is IFromBodyMetadata or IFromServiceMetadata or IFromHeaderMetadata
                or IFromQueryMetadata or IFromRouteMetadata or IFromFormMetadata or Microsoft.Extensions.DependencyInjection.FromKeyedServicesAttribute))
        {
            return false;
        }

        if (!TryFindBindAsync(parameter.ParameterType, out var method)) return false;

        var frame = new BindAsyncFrame(chain, parameter, method);
        variable = frame.Variable;
        return true;
    }

    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Endpoint parameter types are rooted by endpoint discovery; this is the dynamic codegen path. AOT consumers pre-generate via TypeLoadMode.Static.")]
    internal static bool TryFindBindAsync(Type parameterType, [NotNullWhen(true)] out MethodInfo? method)
    {
        var type = parameterType.IsNullable() ? parameterType.GetInnerTypeFromNullable() : parameterType;

        method = null;
        foreach (var candidate in type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy))
        {
            if (candidate.Name != "BindAsync" || candidate.IsGenericMethodDefinition) continue;

            var parameters = candidate.GetParameters();
            var shapeMatches = parameters.Length switch
            {
                1 => parameters[0].ParameterType == typeof(HttpContext),
                2 => parameters[0].ParameterType == typeof(HttpContext) && parameters[1].ParameterType == typeof(ParameterInfo),
                _ => false
            };

            if (!shapeMatches) continue;

            var returnType = candidate.ReturnType;
            if (!returnType.IsGenericType || returnType.GetGenericTypeDefinition() != typeof(ValueTask<>)) continue;

            var returned = returnType.GetGenericArguments()[0];
            if (returned != type && returned != parameterType && Nullable.GetUnderlyingType(returned) != type) continue;

            // Prefer the (HttpContext, ParameterInfo) overload, as Minimal API does
            if (method == null || parameters.Length == 2)
            {
                method = candidate;
            }
        }

        return method != null;
    }
}

internal class BindAsyncFrame : AsyncFrame
{
    private readonly MethodInfo _bindAsync;
    private readonly Type _handlerType;
    private readonly string _methodName;
    private readonly int _position;
    private readonly bool _required;
    private readonly string _parameterName;

    public BindAsyncFrame(HttpChain chain, ParameterInfo parameter, MethodInfo bindAsync)
    {
        _bindAsync = bindAsync;
        _handlerType = chain.Method.HandlerType;
        _methodName = chain.Method.Method.Name;
        _position = parameter.Position;
        _parameterName = parameter.Name!;

        // A null from BindAsync for a parameter that cannot be null is a 400, as in Minimal API
        _required = !parameter.ParameterType.IsNullable() && !isNullableReference(parameter);

        Variable = new Variable(parameter.ParameterType, parameter.Name!.SanitizeFormNameForVariable() + "_bound", this);
    }

    private static bool isNullableReference(ParameterInfo parameter)
    {
        if (parameter.ParameterType.IsValueType) return false;

        var nullability = new NullabilityInfoContext().Create(parameter);
        return nullability.ReadState != NullabilityState.NotNull;
    }

    public Variable Variable { get; }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var declaringType = _bindAsync.DeclaringType!.FullNameInCode();
        var arguments = _bindAsync.GetParameters().Length == 2
            ? $"httpContext, {typeof(HttpEndpointParameters).FullNameInCode()}.{nameof(HttpEndpointParameters.Find)}(typeof({_handlerType.FullNameInCode()}), {_methodName.ToStringLiteral()}, {_position})"
            : "httpContext";

        writer.WriteComment($"GH-6276: bind '{_parameterName}' with its static BindAsync()");
        writer.Write($"var {Variable.Usage} = await {declaringType}.BindAsync({arguments}).ConfigureAwait(false);");
        writeNullCheck(method, writer);

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        var handler = typeof(HttpHandler).FSharpName();
        var parameters = typeof(HttpEndpointParameters).FSharpName();
        var arguments = _bindAsync.GetParameters().Length == 2
            ? $"httpContext, {parameters}.{nameof(HttpEndpointParameters.Find)}(typeof<{_handlerType.FSharpName()}>, {_methodName.ToStringLiteral()}, {_position})"
            : "httpContext";

        writer.WriteComment($"GH-6276: bind '{_parameterName}' with its static BindAsync()");
        writer.Write($"let! {Variable.Usage} = {_bindAsync.DeclaringType!.FSharpName()}.BindAsync({arguments})");

        if (!_required)
        {
            Next?.GenerateFSharpCode(method, writer);
            return;
        }

        writer.Write($"BLOCK:if isNull (box {Variable.Usage}) then");
        writer.Write(
            $"do! {handler}.{nameof(HttpHandler.WriteBindingValueParsingProblem)}(httpContext, \"BindAsync\", {_parameterName.ToStringLiteral()}, null, \"{Variable.VariableType.FullNameInCode()}\")");
        writer.Write(FSharpEmitHelpers.AbortExpression(method));
        writer.FinishBlock();
        writer.Write("BLOCK:else");
        if (Next != null)
        {
            Next.GenerateFSharpCode(method, writer);
        }
        else
        {
            writer.Write(FSharpEmitHelpers.AbortExpression(method));
        }

        writer.FinishBlock();
    }

    private void writeNullCheck(GeneratedMethod method, ISourceWriter writer)
    {

        if (_required)
        {
            writer.Write($"BLOCK:if ({Variable.Usage} == null)");
            writer.Write(
                $"await {nameof(HttpHandler.WriteBindingValueParsingProblem)}(httpContext, \"BindAsync\", {_parameterName.ToStringLiteral()}, null, \"{Variable.VariableType.FullNameInCode()}\").ConfigureAwait(false);");
            writer.Write(method.ToExitStatement());
            writer.FinishBlock();
        }
    }
}

/// <summary>
///     GH-6276. Binds a repeated or comma separated header to an array or list, parsing each element the way the
///     query string binds its arrays.
/// </summary>
internal class ReadHeaderValuesFrame : AsyncFrame, IReadHttpFrame
{
    private readonly Type _elementType;
    private readonly bool _isArray;
    private readonly bool _rejectUnparseableValue;
    private string? _property;

    public ReadHeaderValuesFrame(Type parameterType, string parameterName, string key, bool rejectUnparseableValue)
    {
        Variable = new HttpElementVariable(parameterType, parameterName.SanitizeFormNameForVariable(), this);
        Variable.Name = key;

        _isArray = parameterType.IsArray;
        _elementType = _isArray ? parameterType.GetElementType()! : parameterType.GetGenericArguments()[0];
        _rejectUnparseableValue = rejectUnparseableValue && _elementType != typeof(string);
    }

    public HttpElementVariable Variable { get; }

    /// <summary>
    ///     GH-6861. Mirrors <see cref="WolverineHttpOptions.ParseDateOnlyAsIsoOnly" />
    /// </summary>
    internal bool IsoDateOnly { get; set; }

    public AssignMode Mode { get; private set; } = AssignMode.WriteToVariable;

    public void AssignToProperty(string usage)
    {
        _property = usage;
        Mode = AssignMode.WriteToProperty;
    }

    /// <summary>
    ///     Arrays and IReadOnlyList / IList / List / IEnumerable of a string or of a type Wolverine parses from a string
    /// </summary>
    internal static bool CanRead(Type type)
    {
        if (type.IsArray)
        {
            var element = type.GetElementType()!;
            return element == typeof(string) || RouteParameterStrategy.CanParse(element);
        }

        return ParsedCollectionQueryStringValue.CanParse(type);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_elementType != typeof(string) || Mode != AssignMode.WriteToVariable)
        {
            throw new NotSupportedException(
                "F# code generation supports binding a header collection of strings to a method argument only (GH-6276)");
        }

        writer.WriteComment($"GH-6276: every value of the '{Variable.Name}' header, repeated or comma separated");
        var values = $"{typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.ReadHeaderValues)}(httpContext, {Variable.Name.ToStringLiteral()})";
        writer.Write(_isArray
            ? $"let {Variable.Usage} = {values}.ToArray()"
            : $"let {Variable.Usage} = {values}");

        Next?.GenerateFSharpCode(method, writer);
    }

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        var values = $"{Variable.Usage}_values";
        var list = $"{Variable.Usage}_list";
        var elementAlias = _elementType.FullNameInCode();

        writer.WriteComment($"GH-6276: every value of the '{Variable.Name}' header, repeated or comma separated");
        writer.Write(
            $"var {values} = {typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.ReadHeaderValues)}(httpContext, {Variable.Name.ToStringLiteral()});");

        if (_elementType == typeof(string))
        {
            writer.Write($"var {list} = new System.Collections.Generic.List<string>({values});");
        }
        else
        {
            writer.Write($"var {list} = new System.Collections.Generic.List<{elementAlias}>();");
            writer.Write($"BLOCK:foreach (var {Variable.Usage}_value in {values})");
            writer.Write($"BLOCK:if ({ParsingCode.TryParse(_elementType, $"{Variable.Usage}_value", $"var {Variable.Usage}_parsed", IsoDateOnly)})");
            writer.Write($"{list}.Add({Variable.Usage}_parsed);");
            writer.FinishBlock();

            if (_rejectUnparseableValue)
            {
                writer.Write("BLOCK:else");
                writer.Write(
                    $"await {nameof(HttpHandler.WriteHeaderValueParsingProblem)}(httpContext, {Variable.Name.ToStringLiteral()}, {Variable.Usage}_value, \"{elementAlias}\").ConfigureAwait(false);");
                writer.Write(method.ToExitStatement());
                writer.FinishBlock();
            }

            writer.FinishBlock();
        }

        var value = _isArray ? $"{list}.ToArray()" : list;
        writer.Write(Mode == AssignMode.WriteToVariable
            ? $"{Variable.VariableType.FullNameInCode()} {Variable.Usage} = {value};"
            : $"if ({list}.Count > 0) {_property} = {value};");

        Next?.GenerateCode(method, writer);
    }
}
