using System.Collections.Concurrent;
using System.Reflection;
using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;

namespace Wolverine.Http.CodeGen;

/// <summary>
///     GH-4978. A hand-written strong-typed identifier like <c>readonly record struct OrderId(Guid Value)</c>: a value
///     type with one public constructor taking exactly one argument, a public <c>Value</c> property of that same
///     type, and no <c>TryParse</c> of its own. Wolverine.Http binds it by parsing the inner value and calling the constructor,
///     so a route, query string, form or claim value can bind straight to it.
/// </summary>
internal sealed class SingleValueWrapper
{
    private static readonly ConcurrentDictionary<Type, SingleValueWrapper?> _wrappers = new();

    private SingleValueWrapper(Type wrapperType, Type innerType)
    {
        WrapperType = wrapperType;
        InnerType = innerType;
    }

    public Type WrapperType { get; }
    public Type InnerType { get; }

    public static bool TryFind(Type type, out SingleValueWrapper wrapper)
    {
        wrapper = _wrappers.GetOrAdd(type, build)!;
        return wrapper != null;
    }

    private static SingleValueWrapper? build(Type type)
    {
        // Value types only, which is how strong-typed ids are conventionally written. A reference type with this
        // same shape is far more often something another frame produces -- a middleware result passed into the
        // endpoint, or JasperFx's own TenantId -- and binding it from the query string as well would take the
        // parameter away from that frame.
        if (!type.IsValueType || type.IsPrimitive || type.IsEnum || type.IsGenericTypeDefinition ||
            type.IsNullable())
        {
            return null;
        }

        // A type with its own TryParse keeps taking that path
        if (type.GetMethods(BindingFlags.Public | BindingFlags.Static).Any(x => x.Name == "TryParse"))
        {
            return null;
        }

        var constructors = type.GetConstructors();
        if (constructors.Length != 1) return null;

        var parameters = constructors[0].GetParameters();
        if (parameters.Length != 1) return null;

        var innerType = parameters[0].ParameterType;

        var valueProperty = type.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
        if (valueProperty == null || valueProperty.PropertyType != innerType) return null;

        return innerType == typeof(string) || isParsable(innerType)
            ? new SingleValueWrapper(type, innerType)
            : null;
    }

    private static bool isParsable(Type innerType)
    {
        // TryParseSingleValue<TWrapper, TInner> is constrained to IParsable<TInner>, which every primitive, Guid
        // and date type implements. Enums do not, so they are not supported as the inner value.
        return innerType.IsValueType && !innerType.IsEnum &&
               typeof(IParsable<>).MakeGenericType(innerType).IsAssignableFrom(innerType);
    }

    /// <summary>
    ///     C# condition that parses <paramref name="rawValue" /> into <paramref name="outExpression" />, and is false
    ///     for a null or unparseable value
    /// </summary>
    public string TryParseCode(string rawValue, string outExpression, bool isoDateOnly = false)
    {
        var wrapper = WrapperType.FullNameInCode();

        if (isoDateOnly && InnerType == typeof(DateOnly))
        {
            // GH-6861: a wrapper around a DateOnly reads its inner value as yyyy-MM-dd only, as a bare DateOnly does
            var isoMethod = $"{typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.TryParseIsoDateOnlySingleValue)}";
            return $"{isoMethod}<{wrapper}>({rawValue}, static inner => new {wrapper}(inner), out {outExpression})";
        }

        var method = $"{typeof(HttpHandler).FullNameInCode()}.{nameof(HttpHandler.TryParseSingleValue)}";

        return InnerType == typeof(string)
            ? $"{method}<{wrapper}>({rawValue}, static inner => new {wrapper}(inner), out {outExpression})"
            : $"{method}<{wrapper}, {InnerType.FullNameInCode()}>({rawValue}, static inner => new {wrapper}(inner), out {outExpression})";
    }

    /// <summary>
    ///     The F# tuple form of <see cref="TryParseCode" /> (F# auto-tuples the out argument)
    /// </summary>
    public string FSharpTryParseCode(string rawValue, bool isoDateOnly = false)
    {
        var wrapper = WrapperType.FSharpName();

        if (isoDateOnly && InnerType == typeof(DateOnly))
        {
            var isoMethod = $"{typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.TryParseIsoDateOnlySingleValue)}";
            return $"{isoMethod}<{wrapper}>({rawValue}, System.Func<System.DateOnly, {wrapper}>(fun inner -> {wrapper}(inner)))";
        }

        var method = $"{typeof(HttpHandler).FSharpName()}.{nameof(HttpHandler.TryParseSingleValue)}";

        return InnerType == typeof(string)
            ? $"{method}<{wrapper}>({rawValue}, System.Func<string, {wrapper}>(fun inner -> {wrapper}(inner)))"
            : $"{method}<{wrapper}, {InnerType.FSharpName()}>({rawValue}, System.Func<{InnerType.FSharpName()}, {wrapper}>(fun inner -> {wrapper}(inner)))";
    }
}

internal static class ParsingCode
{
    /// <summary>
    ///     GH-6861. The one format a <see cref="DateOnly" /> value is read in when
    ///     <see cref="WolverineHttpOptions.ParseDateOnlyAsIsoOnly" /> is on
    /// </summary>
    public const string IsoDateOnlyFormat = "yyyy-MM-dd";

    // The same literal in C# and F#
    private const string IsoDateOnlyFormatLiteral = "\"" + IsoDateOnlyFormat + "\"";

    /// <summary>
    ///     C# condition that parses <paramref name="rawValue" /> into <paramref name="outExpression" /> for any
    ///     type <see cref="RouteParameterStrategy.CanParse" /> accepts
    /// </summary>
    public static string TryParse(Type type, string rawValue, string outExpression, bool isoDateOnly = false)
    {
        var typeName = type.FullNameInCode();

        if (isoDateOnly && type == typeof(DateOnly))
        {
            // GH-6861: WolverineHttpOptions.ParseDateOnlyAsIsoOnly reads a DateOnly as yyyy-MM-dd and nothing else
            return $"System.DateOnly.TryParseExact({rawValue}, {IsoDateOnlyFormatLiteral}, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out {outExpression})";
        }

        if (type.IsEnum)
        {
            // Enum names arrive on the wire as strings and must parse case-insensitively. Without ignoreCase a
            // camelCased value (the default System.Text.Json spelling clients see in responses) is dropped.
            return $"{typeName}.TryParse<{typeName}>({rawValue}, true, out {outExpression})";
        }

        if (type.IsBoolean())
        {
            return $"{typeName}.TryParse({rawValue}, out {outExpression})";
        }

        if (SingleValueWrapper.TryFind(type, out var wrapper))
        {
            return wrapper.TryParseCode(rawValue, outExpression, isoDateOnly);
        }

        return $"{typeName}.TryParse({rawValue}, System.Globalization.CultureInfo.InvariantCulture, out {outExpression})";
    }

    /// <summary>
    ///     The F# form of <see cref="TryParse" />: an expression of type <c>bool * T</c>, since F# turns the trailing
    ///     out argument into the second item of a returned tuple. Match it with <c>| true, parsed -> ...</c>.
    /// </summary>
    public static string FSharpTryParse(Type type, string rawValue, bool isoDateOnly = false)
    {
        if (isoDateOnly && type == typeof(DateOnly))
        {
            return $"System.DateOnly.TryParseExact({rawValue}, {IsoDateOnlyFormatLiteral}, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None)";
        }

        if (type.IsEnum)
        {
            // Case-insensitive, as in the C# form. F# cannot reach Enum's static TryParse through the enum type
            return $"System.Enum.TryParse<{type.FSharpName()}>({rawValue}, true)";
        }

        if (type.IsBoolean())
        {
            return $"System.Boolean.TryParse({rawValue})";
        }

        if (SingleValueWrapper.TryFind(type, out var wrapper))
        {
            return wrapper.FSharpTryParseCode(rawValue, isoDateOnly);
        }

        // FullName rather than FSharpName: the F# alias of a primitive (int, decimal...) cannot qualify a static call.
        // A closed generic type's FullName carries its arity and assembly-qualified arguments, so it takes FSharpName
        var typeName = type.IsGenericType ? type.FSharpName() : type.FullName!.Replace('+', '.');
        return $"{typeName}.TryParse({rawValue}, System.Globalization.CultureInfo.InvariantCulture)";
    }
}
