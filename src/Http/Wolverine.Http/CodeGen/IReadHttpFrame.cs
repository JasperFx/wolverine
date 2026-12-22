using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Http;
using Wolverine.Configuration;
using Wolverine.Util;

namespace Wolverine.Http.CodeGen;

public interface IReadHttpFrame : IGeneratesCode
{
    void AssignToProperty(string usage);
    AssignMode Mode { get; }
}

internal enum BindingSource
{
    QueryString,
    Form,
    RouteValue,
    Header
}

internal class ReadHttpFrame : SyncFrame, IReadHttpFrame
{
    private readonly BindingSource _source;

    public ReadHttpFrame(BindingSource source, Type parameterType, string parameterName, bool isOptional = false,
        bool rejectUnparseableValue = false)
    {
        _source = source;
        Variable = new HttpElementVariable(parameterType, parameterName!.SanitizeFormNameForVariable(), this);

        _isOptional = isOptional;
        _isNullable = parameterType.IsNullable();
        _rawType = _isNullable ? parameterType.GetInnerTypeFromNullable() : parameterType;

        // GH-3372 strict query string binding, and the same for headers: only applies to parsed
        // (non-string) values. The 400 + ProblemDetails short circuit writes the response asynchronously,
        // so the frame has to force the generated method into async mode.
        _rejectUnparseableValue = rejectUnparseableValue
                                  && source is BindingSource.QueryString or BindingSource.Header
                                  && _rawType != typeof(string);
        if (_rejectUnparseableValue)
        {
            IsAsync = true;
        }
    }

    public HttpElementVariable Variable { get; }

    /// <summary>
    ///     GH-6861. Mirrors <see cref="WolverineHttpOptions.ParseDateOnlyAsIsoOnly" />: a <see cref="DateOnly" /> value
    ///     (or one wrapped in a single-value type) is read as <c>yyyy-MM-dd</c> with the invariant culture only
    /// </summary>
    internal bool IsoDateOnly { get; set; }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        if (_source != BindingSource.Form) yield break;

        _form = chain.FindVariable(typeof(IFormCollection));
        yield return _form;
    }

    /// <summary>
    /// GH-5099: the C# literal of the bound parameter's declared default value, or null for none.
    /// A value missing from the request keeps it, as in ASP.NET Core Minimal APIs.
    /// </summary>
    internal string? DefaultValueCode { get; private set; }

    /// <summary>
    /// GH-5099: initialize the bound variable with the parameter's declared C# default value
    /// (<c>int limit = 100</c>) rather than the type's default, so a request that omits the value
    /// binds the declared default. A present, parseable value still overwrites it.
    /// </summary>
    internal void UseDeclaredDefaultOf(ParameterInfo parameter)
    {
        // A required route value 404s when missing, so it never needs a default
        if (_source == BindingSource.RouteValue && !_isOptional) return;

        if (DefaultValueCode != null) return;

        DefaultValueCode = DeclaredDefaultValue.CodeFor(parameter);
        if (DefaultValueCode != null)
        {
            Variable.DeclaredDefaultValue = parameter.DefaultValue;
        }
    }

    /// <summary>
    /// The query string key, route argument name, or form element name. Mirrors Variable.Name
    /// </summary>
    public string Key
    {
        get => Variable.Name;
        set => Variable.Name = value;
    }

    // The key is application text, such as [FromQuery(Name = "...")], so it goes out as an escaped literal
    private string keyLiteral => Key.ToStringLiteral();

    // string array out of query string will be "special"
    private string rawValueSource()
    {
        switch (_source)
        {
            case BindingSource.Form:
                return $"{_form!.Usage}[{keyLiteral}]";
            
            case BindingSource.Header:
                return $"{nameof(HttpHandler.ReadSingleHeaderValue)}(httpContext, {keyLiteral})";
            
            case BindingSource.QueryString:
                // TODO -- watch for arrays!!!
                return $"httpContext.Request.Query[{keyLiteral}]";
            
            case BindingSource.RouteValue:
                return $"(string?)httpContext.GetRouteValue({keyLiteral})";
            
            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    // type.TryParse(raw value, out {assignedExpression})
    private string tryParseExpression(string assignedExpression)
    {
        var rawValue = $"{Variable.Usage}_rawValue";
        var parse = ParsingCode.TryParse(_rawType, rawValue, assignedExpression, IsoDateOnly);

        // Enum, bool and single-value wrapper parsing all accept a null raw value
        if (_rawType.IsEnum || _rawType.IsBoolean() || SingleValueWrapper.TryFind(_rawType, out _))
        {
            return parse;
        }

        return $"{rawValue} != null && {parse}";
    }
    
    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_rawType == typeof(string))
        {
            writeStringValue(writer, method);
        }
        else
        {
            writeParsedValue(writer, method);
        }

        // TODO -- going to do special cases for query string arrays, maybe form arrays?



        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        if (_rawType == typeof(string))
        {
            writeStringValueFSharp(method, writer);
        }
        else
        {
            writeParsedValueFSharp(method, writer);
        }
    }

    // GH-6843: the bound value goes to a new local, or to the property of the [FromQuery] or [AsParameters] type
    // that absorbed this frame
    private string fsharpAssignment(string expression)
    {
        return Mode == AssignMode.WriteToVariable
            ? $"{Variable.FSharpAssignmentUsage} = {expression}"
            : $"{_property} <- {expression}";
    }

    private string fsharpTarget => Mode == AssignMode.WriteToVariable ? Variable.Usage : _property!;

    private void writeStringValueFSharp(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write(fsharpAssignment(fsharpRawValueSource()));

        if (_source == BindingSource.RouteValue && !_isOptional)
        {
            // A missing required route value 404s and aborts. F# has no early return, so the rest of
            // the chain renders inside the else branch.
            writer.Write($"BLOCK:if isNull ({fsharpTarget}) then");
            writeStatusAbort(method, writer);
            writer.FinishBlock();
            writer.Write("BLOCK:else");
            WriteNextOrUnit(method, writer);
            writer.FinishBlock();
        }
        else
        {
            Next?.GenerateFSharpCode(method, writer);
        }
    }

    private void writeParsedValueFSharp(GeneratedMethod method, ISourceWriter writer)
    {
        var raw = $"{Variable.Usage}_rawValue";
        writer.Write($"let {raw} = {fsharpRawValueSource()}");

        if (_source == BindingSource.RouteValue && !_isNullable && !_isOptional && Mode == AssignMode.WriteToVariable)
        {
            // Required route value: null or parse-failure 404s + aborts; success binds the variable and
            // renders the rest of the chain in the success match arm (no F# early return).
            writer.Write($"BLOCK:if isNull {raw} then");
            writeStatusAbort(method, writer);
            writer.FinishBlock();
            writer.Write("BLOCK:else");
            writer.Write($"BLOCK:match {fsharpTryParse(raw)} with");
            writer.Write($"BLOCK:| true, {Variable.Usage} ->");
            WriteNextOrUnit(method, writer);
            writer.FinishBlock();
            writer.Write("BLOCK:| _ ->");
            writeStatusAbort(method, writer);
            writer.FinishBlock();
            writer.FinishBlock(); // match
            writer.FinishBlock(); // else
            return;
        }

        // GH-6843: the (bool * T) the TryParse returns, read with fst/snd rather than a tuple pattern, since a
        // pattern identifier taken from a capitalized property name is warning FS0049
        var parsed = $"{Variable.Usage}_parsed";
        writer.Write($"let {parsed} = {fsharpTryParse(raw)}");

        var reject = fsharpRejection(raw, parsed);
        if (reject == null)
        {
            // Lenient query, form or header binding: bind the parsed value or the default, then continue
            writeParsedAssignmentFSharp(writer, parsed);
            Next?.GenerateFSharpCode(method, writer);
            return;
        }

        writer.Write($"BLOCK:if {reject.Value.Condition} then");
        reject.Value.WriteAction(method, writer);
        writer.FinishBlock();
        writer.Write("BLOCK:else");
        writeParsedAssignmentFSharp(writer, parsed);
        WriteNextOrUnit(method, writer);
        writer.FinishBlock();
    }

    private void writeParsedAssignmentFSharp(ISourceWriter writer, string parsed)
    {
        var typeName = _rawType.FSharpName();
        var value = _isNullable ? $"System.Nullable<{typeName}>(snd {parsed})" : $"snd {parsed}";

        if (Mode == AssignMode.WriteToVariable)
        {
            var missing = _isNullable ? $"System.Nullable<{typeName}>()" : $"Unchecked.defaultof<{typeName}>";
            writer.Write($"{Variable.FSharpAssignmentUsage} = if fst {parsed} then {value} else {missing}");
        }
        else
        {
            // As in C#, a property keeps its initializer unless the value parses
            writer.Write($"if fst {parsed} then {_property} <- {value}");
        }
    }

    /// <summary>
    ///     When a present value that does not parse stops the request: strict query string and header binding
    ///     (GH-3372) answers 400 with a ProblemDetails, and an optional or nullable route value answers 404
    /// </summary>
    private (string Condition, Action<GeneratedMethod, ISourceWriter> WriteAction)? fsharpRejection(string raw,
        string parsed)
    {
        if (_rejectUnparseableValue)
        {
            var writeProblem = _source == BindingSource.Header
                ? nameof(HttpHandler.WriteHeaderValueParsingProblem)
                : nameof(HttpHandler.WriteQueryValueParsingProblem);
            var problem =
                $"{typeof(HttpHandler).FSharpName()}.{writeProblem}(httpContext, {keyLiteral}, {raw}, \"{_rawType.FullNameInCode()}\")";

            return ($"not (fst {parsed}) && not (System.String.IsNullOrEmpty({raw}))", (method, writer) =>
            {
                // Inside a task { } body the write is awaited. When the body is a bare trailing Task expression
                // (AsyncMode.ReturnFromLastNode), every branch must itself be a Task, and this one is the write's
                writer.Write(method.AsyncMode == AsyncMode.AsyncTask ? $"do! {problem}" : problem);
            });
        }

        if (_source == BindingSource.RouteValue)
        {
            // A required route value 404s when it is missing too; an optional or nullable one only when it is
            // present and does not parse
            var condition = _isNullable || _isOptional
                ? $"not (fst {parsed}) && not (System.String.IsNullOrWhiteSpace({raw}))"
                : $"not (fst {parsed})";

            return (condition, (method, writer) => writeStatusAbort(method, writer));
        }

        return null;
    }

    private void WriteNextOrUnit(GeneratedMethod method, ISourceWriter writer)
    {
        if (Next != null)
        {
            Next.GenerateFSharpCode(method, writer);
        }
        else
        {
            writer.Write(FSharpEmitHelpers.AbortExpression(method));
        }
    }

    private static void writeStatusAbort(GeneratedMethod method, ISourceWriter writer)
    {
        writer.Write($"httpContext.Response.{nameof(HttpResponse.StatusCode)} <- 404");
        writer.Write(FSharpEmitHelpers.AbortExpression(method));
    }

    // The F# tuple form of the C# out-parameter TryParse (F# auto-tuples the out arg).
    private string fsharpTryParse(string raw) => ParsingCode.FSharpTryParse(_rawType, raw, IsoDateOnly);

    private string fsharpRawValueSource()
    {
        switch (_source)
        {
            case BindingSource.Form:
                return $"{_form!.FSharpUsage}.[{keyLiteral}].ToString()";

            case BindingSource.Header:
                return $"{typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.ReadSingleHeaderValue)}(httpContext, {keyLiteral})";

            case BindingSource.QueryString:
                return $"httpContext.Request.Query.[{keyLiteral}].ToString()";

            case BindingSource.RouteValue:
                return $"(httpContext.GetRouteValue({keyLiteral}) :?> string)";

            default:
                throw new ArgumentOutOfRangeException();
        }
    }

    private void writeStringValue(ISourceWriter writer, GeneratedMethod method)
    {
        var assignTo = Mode == AssignMode.WriteToVariable ? $"{stringDeclaration()} {Variable.Usage}" : _property;

        if (DefaultValueCode != null)
        {
            // GH-5099: a missing value keeps the parameter's declared default
            writer.Write($"{assignTo} = (string?){rawValueSource()} ?? {DefaultValueCode};");
        }
        else
        {
            writer.Write($"{assignTo} = {rawValueSource()};");
        }
        
        if (_source == BindingSource.RouteValue)
        {
            var check = Mode == AssignMode.WriteToVariable ? Variable.Usage : _property;

            if (!_isOptional)
            {
                writer.Write($"BLOCK:if({check} == null)");
                writer.WriteLine(
                    $"httpContext.Response.{nameof(HttpResponse.StatusCode)} = 404;");
                writer.WriteLine(method.ToExitStatement());
                writer.FinishBlock();
            }
        }
    }

    /// <summary>
    ///     GH-6896. A query string or form value is a <c>StringValues</c>, so <c>var</c> would declare the local as one
    ///     while <see cref="Variable" /> claims a string, and any later frame that uses a string member on it
    ///     (<c>.Length</c>, <c>.Trim()</c>) would not compile. Declaring it <c>string?</c> converts once, at the
    ///     declaration, exactly as passing it to the handler did. Header and route values are strings already.
    /// </summary>
    private string stringDeclaration()
    {
        return _source is BindingSource.QueryString or BindingSource.Form ? "string?" : "var";
    }

    private void writeParsedValue(ISourceWriter writer, GeneratedMethod method)
    {
        writer.Write($"string {Variable.Usage}_rawValue = {rawValueSource()};");
        
        if (Mode == AssignMode.WriteToVariable)
        {
            // GH-5099: start from the parameter's declared default, so a missing (or, in lenient mode,
            // unparseable) value keeps it, as ASP.NET Core Minimal APIs do
            writer.Write($"{Variable.VariableType.FullNameInCode()} {Variable.Usage} = {DefaultValueCode ?? "default"};");
        }
        
        var assignmentLine = Mode == AssignMode.WriteToVariable ? "" : $"{_property} = {Variable.Usage};";
        var outUsage = Mode == AssignMode.WriteToVariable ? Variable.Usage : $"var {Variable.Usage}";
        
        // A failed TryParse writes the type's default into its out argument, and enum/bool parsing runs even
        // on a missing value, so a declared default (GH-5099) parses into a temporary just like a nullable
        if (_isNullable || DefaultValueCode != null)
        {
            outUsage = $"var {Variable.Usage}_parsed";

            var assignTo = Mode == AssignMode.WriteToVariable ? Variable.Usage : _property;
            assignmentLine = $"{assignTo} = {Variable.Usage}_parsed;";
        }

        writer.Write("");
        writer.Write($"BLOCK:if ({tryParseExpression(outUsage)})");
        writer.Write(assignmentLine);

        writer.FinishBlock();

        if (_rejectUnparseableValue)
        {
            // GH-3372 strict query binding: a query string value (or header) that is *present* but
            // unparseable short-circuits the request with a 400 ProblemDetails naming the offending
            // parameter, matching ASP.NET Core minimal API binding. A *missing* value falls through and
            // keeps the parameter's default / property initializer in both modes.
            var writeProblem = _source == BindingSource.Header
                ? nameof(HttpHandler.WriteHeaderValueParsingProblem)
                : nameof(HttpHandler.WriteQueryValueParsingProblem);

            writer.Write($"BLOCK:else if (!string.IsNullOrEmpty({Variable.Usage}_rawValue))");
            writer.Write(
                $"await {writeProblem}(httpContext, {keyLiteral}, {Variable.Usage}_rawValue, \"{_rawType.FullNameInCode()}\").ConfigureAwait(false);");
            writer.Write(method.ToExitStatement());
            writer.FinishBlock();
        }

        if (_source == BindingSource.RouteValue)
        {
            if (_isNullable || _isOptional)
            {
                writer.Write($"BLOCK:else if (!string.IsNullOrWhiteSpace({Variable.Usage}_rawValue))");
            }
            else
            {
                writer.WriteElse();
            }

            writer.WriteLine(
                $"httpContext.Response.{nameof(HttpResponse.StatusCode)} = 404;");
            writer.WriteLine(method.ToExitStatement());
            writer.FinishBlock();
        }
    }


    private string? _property;
    private Variable? _form;
    private readonly bool _isOptional;
    private readonly bool _isNullable;
    private readonly Type _rawType;
    private readonly bool _rejectUnparseableValue;

    public void AssignToProperty(string usage)
    {
        _property = usage;
        Mode = AssignMode.WriteToProperty;
    }

    public AssignMode Mode { get; private set; } = AssignMode.WriteToVariable;
}