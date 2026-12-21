using System.Reflection;
using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Runtime;

namespace Wolverine.Http.CodeGen;

internal class FromQueryAttributeUsage : IParameterStrategy
{
    public bool TryMatch(HttpChain chain, IServiceContainer container, ParameterInfo parameter, out Variable? variable)
    {
        variable = default;
        if (!parameter.HasAttribute<FromQueryAttribute>())
        {
            return false;
        }

        if (!IsComplexQueryStringType(parameter.ParameterType)) return false;

        chain.ComplexQueryStringType = parameter.ParameterType;

        variable = new QueryStringBindingFrame(parameter.ParameterType, chain).Variable;
        return true;
    }

    /// <summary>
    /// Is a [FromQuery] parameter of this type bound by flattening it into one query string value per
    /// member, rather than being read from a single query string key? Simple values (including the date,
    /// time and Guid types that read as a single value) bind directly.
    /// </summary>
    internal static bool IsComplexQueryStringType(Type parameterType)
    {
        if (parameterType.IsSimple()) return false;
        if (parameterType.IsNullable() && parameterType.GetInnerTypeFromNullable().IsSimple()) return false;
        // decimal is a single query-string value like the other numerics, but JasperFx's IsSimple() does not
        // treat it as simple, so without this it falls into the flattening path: non-nullable `decimal` then
        // throws ("System.Decimal has multiple constructors") and `decimal?` silently binds/describes from a
        // key named "value" (Nullable<decimal>'s constructor parameter) instead of the parameter's own name.
        if (parameterType.IsTypeOrNullableOf<decimal>()) return false;
        if (parameterType.IsTypeOrNullableOf<DateTime>()) return false;
        if (parameterType.IsTypeOrNullableOf<DateTimeOffset>()) return false;
        if (parameterType.IsTypeOrNullableOf<DateOnly>()) return false;
        if (parameterType.IsTypeOrNullableOf<TimeOnly>()) return false;
        if (parameterType.IsTypeOrNullableOf<TimeSpan>()) return false;
        if (parameterType.IsTypeOrNullableOf<Guid>()) return false;

        // GH-3602: an array or supported collection of a bindable simple element (string[], int[],
        // List<Guid>, IReadOnlyList<int>, ...) binds from *repeated* query values through the same path
        // as the attribute-less form, not by member-flattening. Arrays in particular expose no public
        // constructor, so routing one into QueryStringBindingFrame throws at discovery. Declining here
        // lets these fall through to QueryStringParameterStrategy / TryFindOrCreateQuerystringValue, whose
        // ParsedArrayQueryStringValue / ParsedCollectionQueryStringValue frames already handle them.
        if (IsBindableQueryStringCollection(parameterType)) return false;

        return true;
    }

    /// <summary>
    /// Is this an array or supported generic collection whose element type the query-string binder can read
    /// directly (string or any <see cref="RouteParameterStrategy.CanParse"/> type)? Mirrors the collection
    /// branches of <see cref="HttpChain.TryFindOrCreateQuerystringValue(Type, string, string?)"/> so the
    /// attribute-decorated and attribute-less forms bind identically. See GH-3602.
    /// </summary>
    internal static bool IsBindableQueryStringCollection(Type parameterType)
    {
        if (parameterType.IsArray)
        {
            var elementType = parameterType.GetElementType()!;
            return elementType == typeof(string) || RouteParameterStrategy.CanParse(elementType);
        }

        return ParsedCollectionQueryStringValue.CanParse(parameterType);
    }
}

internal class QueryStringBindingFrame : SyncFrame
{
    private readonly ConstructorInfo _constructor;
    private readonly List<Variable> _parameters = [];
    private readonly List<IGeneratesCode> _props = [];

    public QueryStringBindingFrame(Type queryType, HttpChain chain)
    {
        Variable = new Variable(queryType, this);

        // GH-6843: a [<CLIMutable>] F# record binds through its record constructor
        _constructor = BindingConstructor.For(queryType);
        foreach (var parameter in _constructor.GetParameters())
        {
            var queryStringVariable = chain.TryFindOrCreateQuerystringValue(parameter);
            _parameters.Add(queryStringVariable!);
        }

        // Here's the limitation, either it's all ctor args, or all settable props
        if (!_constructor.GetParameters().Any())
        {
            foreach (var propertyInfo in queryType.GetProperties().Where(x => x.CanWrite))
            {
                var queryStringName = propertyInfo.Name;
                if (propertyInfo.TryGetAttribute<FromQueryAttribute>(out var att))
                {
                    queryStringName = att.Name;
                }
                
                var queryStringVariable =
                    chain.TryFindOrCreateQuerystringValue(propertyInfo.PropertyType, queryStringName!);

                if (queryStringVariable is not null)
                {
                    queryStringVariable.BoundParameter ??= new PropertyAsParameterInfo(propertyInfo);
                }

                if (queryStringVariable?.Creator is IReadHttpFrame frame)
                {
                    frame.AssignToProperty($"{Variable.Usage}.{propertyInfo.Name}");
                    _props.Add(frame);
                }
            }
        }
    }

    public Variable Variable { get; }

    public record SettableProperty(PropertyInfo Property, Variable Variable);

    public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Binding QueryString values to the argument marked with [FromQuery]");
        var arguments = _parameters.Select(x => x.Usage).Join(", ");

        writer.Write($"var {Variable.Usage} = new {Variable.VariableType.FullNameInCode()}({arguments});");

        foreach (var frame in _props)
        {
            frame.GenerateCode(method, writer);
        }

        Next?.GenerateCode(method, writer);
    }

    public override void GenerateFSharpCode(GeneratedMethod method, ISourceWriter writer)
    {
        writer.WriteComment("Binding QueryString values to the argument marked with [FromQuery]");

        // A record expression for an F# record, a constructor call otherwise, with a type annotation because F#
        // record type inference can pick the wrong record when field names are ambiguous across opened namespaces
        writer.Write(BindingConstructor.FSharpConstruction(Variable, _constructor, _parameters));

        // GH-6843: the settable properties bind nested, so one that answers 400 for an unparseable value writes the
        // rest of the method in its else branch (F# has no early return)
        var rest = FSharpInlineFrames.NextOf(this);
        foreach (var frame in _props.OfType<Frame>().Reverse())
        {
            rest = FSharpInlineFrames.Through(frame, rest);
        }

        rest(method, writer);
    }

    public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
    {
        foreach (var parameter in _parameters)
        {
            yield return parameter;
        }
    }
}