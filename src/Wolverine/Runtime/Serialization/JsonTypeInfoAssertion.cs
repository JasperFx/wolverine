using System.Text;
using System.Text.Json;
using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;

namespace Wolverine.Runtime.Serialization;

/// <summary>
///     GH-6566. One type that System.Text.Json is asked to read or write somewhere in the application, and that the
///     resolvers configured for it cannot produce a <see cref="System.Text.Json.Serialization.Metadata.JsonTypeInfo" />
///     for.
/// </summary>
/// <param name="Type">The type with no metadata</param>
/// <param name="Serializer">The JSON options that were asked for it, e.g. the HTTP JSON options</param>
/// <param name="Usage">Where the application uses it, e.g. the request body of one endpoint</param>
public record MissingJsonTypeInfo(Type Type, string Serializer, string Usage);

/// <summary>
///     GH-6566. Thrown at startup by an application in <see cref="TypeLoadMode.Static" /> with reflection-based
///     System.Text.Json turned off (a Native AOT publish) when a type it reads or writes as JSON has no
///     <see cref="System.Text.Json.Serialization.Metadata.JsonTypeInfo" /> in the resolvers configured for it.
///     Without this check each one fails at runtime instead, on the first request or message that needs it.
///     Turn it off with <see cref="WolverineOptions.AssertAllJsonTypeInfoExists" />.
/// </summary>
public class MissingJsonTypeInfoException : Exception
{
    public MissingJsonTypeInfoException(IReadOnlyList<MissingJsonTypeInfo> missing) : base(buildMessage(missing))
    {
        Missing = missing;
    }

    /// <summary>
    ///     Every type that has no metadata, with where it is used
    /// </summary>
    public IReadOnlyList<MissingJsonTypeInfo> Missing { get; }

    private static string buildMessage(IReadOnlyList<MissingJsonTypeInfo> missing)
    {
        var builder = new StringBuilder();
        builder.Append(
            $"Wolverine is loading pre-generated code (TypeLoadMode.Static) with reflection-based System.Text.Json turned off, as in a Native AOT publish, and {missing.Count} type(s) read or written as JSON have no JsonTypeInfo in the resolvers configured for them. Each would fail at runtime, on the first request or message that needs it:");
        builder.AppendLine();

        foreach (var group in missing.GroupBy(x => x.Serializer))
        {
            builder.AppendLine();
            builder.AppendLine($"  {group.Key}:");
            foreach (var type in group)
            {
                builder.AppendLine($"    - {type.Type.FullNameInCode()}: {type.Usage}");
            }
        }

        builder.AppendLine();
        builder.Append(
            "Add each type to the source generated JsonSerializerContext ([JsonSerializable(typeof(...))]) in the resolver chain named above. ");
        builder.Append(
            $"To start anyway, set {nameof(WolverineOptions)}.{nameof(WolverineOptions.AssertAllJsonTypeInfoExists)} = false. See https://wolverinefx.net/guide/aot.html");

        return builder.ToString();
    }
}

/// <summary>
///     GH-6566. Collects the types an application reads and writes with System.Text.Json, asks the resolvers
///     configured for each whether they can produce its metadata, and throws one
///     <see cref="MissingJsonTypeInfoException" /> naming every type that they cannot.
/// </summary>
internal class JsonTypeInfoAssertion
{
    private readonly List<MissingJsonTypeInfo> _missing = [];
    private readonly HashSet<(JsonSerializerOptions, Type)> _checked = [];

    /// <summary>
    ///     Whether the check runs: on, <see cref="TypeLoadMode.Static" />, reflection-based System.Text.Json off, and not
    ///     inside a <c>codegen</c> command, which runs against an application whose generated code does not exist yet
    /// </summary>
    internal static bool Applies(bool enabled, TypeLoadMode mode, bool reflectionEnabledByDefault, bool withinCodegenCommand)
    {
        return enabled && mode == TypeLoadMode.Static && !reflectionEnabledByDefault && !withinCodegenCommand;
    }

    internal static bool Applies(WolverineOptions options)
    {
        if (options.AssertJsonTypeInfoInAnyModeForTesting)
        {
            return options.AssertAllJsonTypeInfoExists;
        }

        return Applies(options.AssertAllJsonTypeInfoExists, options.CodeGeneration.TypeLoadMode,
            JsonSerializer.IsReflectionEnabledByDefault, DynamicCodeBuilder.WithinCodegenCommand);
    }

    /// <summary>
    ///     Record that <paramref name="type" /> is read or written with <paramref name="options" />. Checked once per
    ///     options and type; the first usage is the one reported.
    /// </summary>
    public void Require(JsonSerializerOptions options, string serializer, Type type, string usage)
    {
        if (type == typeof(void) || type == typeof(object) || type.IsGenericTypeDefinition || type.IsGenericParameter)
        {
            return;
        }

        if (!_checked.Add((options, type))) return;

        if (!CanResolve(options, type))
        {
            _missing.Add(new MissingJsonTypeInfo(type, serializer, usage));
        }
    }

    public IReadOnlyList<MissingJsonTypeInfo> Missing => _missing;

    /// <summary>
    ///     Asks the resolver chain exactly as System.Text.Json would. A resolver that throws, or options that name no
    ///     resolver at all while reflection is off, count as no metadata.
    /// </summary>
    internal static bool CanResolve(JsonSerializerOptions options, Type type)
    {
        try
        {
            return options.TypeInfoResolver?.GetTypeInfo(type, options) != null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public void AssertAll()
    {
        if (_missing.Count > 0)
        {
            throw new MissingJsonTypeInfoException(_missing.ToArray());
        }
    }
}
