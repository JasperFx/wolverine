using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Wolverine.Http;

/// <summary>
///     GH-6277. A JSON Merge Patch (RFC 7386, <c>application/merge-patch+json</c>) request body for a <typeparamref name="T" />.
///     It remembers which members the request sent, so a member that is absent and a member that is sent as <c>null</c>
///     are different things: <see cref="ApplyTo" /> leaves the first alone and clears the second.
/// </summary>
/// <remarks>
///     Use it as the request body of a <c>PATCH</c> endpoint. The endpoint accepts <c>application/merge-patch+json</c>
///     as well as <c>application/json</c>. Members are matched by their JSON names, so the application's naming policy
///     and <c>[JsonPropertyName]</c> apply.
/// </remarks>
[JsonConverter(typeof(MergePatchJsonConverterFactory))]
public sealed class MergePatch<T> where T : class
{
    internal MergePatch(JsonObject patch, JsonSerializerOptions options)
    {
        Document = patch;
        Options = options;
    }

    /// <summary>
    ///     The patch document as the request sent it
    /// </summary>
    public JsonObject Document { get; }

    internal JsonSerializerOptions Options { get; }

    /// <summary>
    ///     Did the request send this member, whatever its value, <c>null</c> included?
    /// </summary>
    public bool Has<TMember>(Expression<Func<T, TMember>> member)
    {
        return Document.ContainsKey(jsonNameOf(member));
    }

    /// <summary>
    ///     The value the request sent for this member. False when the member is absent; true with a <c>null</c> value
    ///     when the request sent <c>null</c>.
    /// </summary>
    public bool TryGet<TMember>(Expression<Func<T, TMember>> member, out TMember? value)
    {
        value = default;
        if (!Document.TryGetPropertyValue(jsonNameOf(member), out var node)) return false;

        value = node == null ? default : node.Deserialize<TMember>((JsonTypeInfo<TMember>)Options.GetTypeInfo(typeof(TMember)));
        return true;
    }

    /// <summary>
    ///     Apply the patch to <paramref name="target" /> in place, as RFC 7386 describes: every member the patch sends is
    ///     set, <c>null</c> clears it, a nested object is merged member by member into the current value, and every
    ///     member the patch leaves out is left alone.
    /// </summary>
    /// <exception cref="MergePatchException">When a member cannot be set: unknown, read only, or the wrong type</exception>
    public void ApplyTo(T target)
    {
        var errors = new List<string>();
        apply(target, Options.GetTypeInfo(typeof(T)), Document, "", errors);
        if (errors.Count > 0) throw new MergePatchException(errors);
    }

    /// <summary>
    ///     Apply the patch to <paramref name="target" /> in place, and say what went wrong as a 422
    ///     <see cref="ProblemDetails" />. Returns <see cref="WolverineContinue.NoProblems" /> on success, so it can be the
    ///     return value of a <c>Validate</c> or <c>Before</c> method.
    /// </summary>
    public ProblemDetails ApplyToOrProblem(T target)
    {
        try
        {
            ApplyTo(target);
            return WolverineContinue.NoProblems;
        }
        catch (MergePatchException e)
        {
            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status422UnprocessableEntity,
                Title = "The merge patch could not be applied",
                Detail = string.Join("; ", e.Errors)
            };

            problem.Extensions["errors"] = e.Errors;
            return problem;
        }
    }

    private string jsonNameOf<TMember>(Expression<Func<T, TMember>> member)
    {
        if (member.Body is not MemberExpression { Member: var info })
        {
            throw new ArgumentOutOfRangeException(nameof(member), "Use a member of the patched type, like x => x.Name");
        }

        var property = Options.GetTypeInfo(typeof(T)).Properties
            .FirstOrDefault(x => x.AttributeProvider is MemberInfo m && m.Name == info.Name);

        return property?.Name ?? info.Name;
    }

    private void apply(object target, JsonTypeInfo typeInfo, JsonObject patch, string path, List<string> errors)
    {
        foreach (var (name, value) in patch)
        {
            var property = typeInfo.Properties.FirstOrDefault(x => x.Name == name) ??
                           typeInfo.Properties.FirstOrDefault(x => string.Equals(x.Name, name, StringComparison.OrdinalIgnoreCase));

            var memberPath = path.Length == 0 ? name : $"{path}.{name}";

            if (property == null)
            {
                errors.Add($"'{memberPath}' is not a member of {typeInfo.Type.Name}");
                continue;
            }

            // A nested object merges into the current value rather than replacing it
            if (value is JsonObject nested && property.Get?.Invoke(target) is { } current)
            {
                var nestedInfo = Options.GetTypeInfo(property.PropertyType);
                if (nestedInfo.Kind == JsonTypeInfoKind.Object)
                {
                    apply(current, nestedInfo, nested, memberPath, errors);
                    continue;
                }
            }

            if (property.Set == null)
            {
                errors.Add($"'{memberPath}' cannot be changed");
                continue;
            }

            try
            {
                if (value == null)
                {
                    if (property.PropertyType.IsValueType && Nullable.GetUnderlyingType(property.PropertyType) == null)
                    {
                        errors.Add($"'{memberPath}' cannot be null");
                        continue;
                    }

                    property.Set(target, null);
                }
                else
                {
                    property.Set(target, value.Deserialize(Options.GetTypeInfo(property.PropertyType)));
                }
            }
            catch (JsonException e)
            {
                errors.Add($"'{memberPath}': {e.Message}");
            }
        }
    }
}

/// <summary>
///     GH-6277. A <see cref="MergePatch{T}" /> could not be applied
/// </summary>
public sealed class MergePatchException : Exception
{
    public MergePatchException(IReadOnlyList<string> errors) : base(
        "The merge patch could not be applied: " + string.Join("; ", errors))
    {
        Errors = errors;
    }

    public IReadOnlyList<string> Errors { get; }
}

internal static class MergePatchTypes
{
    internal static bool IsMergePatch(Type? type)
        => type is { IsGenericType: true } && type.GetGenericTypeDefinition() == typeof(MergePatch<>);

    /// <summary>
    ///     GH-6290. The type the OpenAPI document describes a request body of this type as. A merge patch is
    ///     written as a JSON object with the members of its T, so it is described as T: MergePatch&lt;T&gt; itself
    ///     has no public members, and was described as an object with no properties, which a generated client
    ///     can only take as untyped JSON.
    /// </summary>
    internal static Type DescribedRequestType(Type requestType)
        => IsMergePatch(requestType) ? requestType.GetGenericArguments()[0] : requestType;
}

internal sealed class MergePatchJsonConverterFactory : JsonConverterFactory
{
    public override bool CanConvert(Type typeToConvert) => MergePatchTypes.IsMergePatch(typeToConvert);

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Closes MergePatchJsonConverter<T> over the T of a MergePatch<T> the application declared.")]
    [UnconditionalSuppressMessage("Trimming", "IL2070",
        Justification = "Closes MergePatchJsonConverter<T> over the T of a MergePatch<T> the application declared.")]
    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options)
    {
        var converterType = typeof(MergePatchJsonConverter<>).MakeGenericType(typeToConvert.GetGenericArguments()[0]);
        return (JsonConverter)Activator.CreateInstance(converterType)!;
    }
}

internal sealed class MergePatchJsonConverter<T> : JsonConverter<MergePatch<T>> where T : class
{
    public override MergePatch<T>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        var node = JsonNode.Parse(ref reader);
        if (node is not JsonObject patch)
        {
            throw new JsonException("A merge patch must be a JSON object");
        }

        return new MergePatch<T>(patch, options);
    }

    public override void Write(Utf8JsonWriter writer, MergePatch<T> value, JsonSerializerOptions options)
    {
        value.Document.WriteTo(writer, options);
    }
}
