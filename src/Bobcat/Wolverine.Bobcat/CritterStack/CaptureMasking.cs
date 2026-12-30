using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using System.Text.RegularExpressions;
using JasperFx;

namespace Bobcat.CritterStack;

/// <summary>
/// GH-7084. The last thing every soak capture file goes through: a string that looks like a connection string, a
/// credential or an authorization header is masked, wherever it came from. A capture may be uploaded as a CI artifact.
/// </summary>
internal static partial class CaptureMasking
{
    public const string Mask = "***";

    // From the server on, the rest of the line: a connection string has no other end that every provider agrees on
    [GeneratedRegex(@"\b(host|server|data source|datasource|addr|address|network address|endpoint)\s*=\s*[^\r\n]*", RegexOptions.IgnoreCase)]
    private static partial Regex connectionString();

    [GeneratedRegex(@"\b([\w-]*(?:password|passwd|pwd|secret|token|api[_-]?key|access[_-]?key|account[_-]?key|credentials?))(""?\s*[=:]\s*)(""[^""]*""|'[^']*'|[^;\s,&""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex credential();

    // With an equals sign only: "user:42" is as likely a stream key
    [GeneratedRegex(@"\b(sharedaccess\w+|signature|sig|user id|uid|user ?name|user)(\s*=\s*)(""[^""]*""|'[^']*'|[^;\s,&""']+)", RegexOptions.IgnoreCase)]
    private static partial Regex account();

    // Npgsql and SqlClient name the login a server refused
    [GeneratedRegex(@"\b(user|login|role)\s+(""[^""]*""|'[^']*')", RegexOptions.IgnoreCase)]
    private static partial Regex login();

    [GeneratedRegex(@"://[^/\s@]+@")]
    private static partial Regex userInfo();

    [GeneratedRegex(@"\b(bearer|basic|negotiate|digest)\s+[A-Za-z0-9+/=._~-]{8,}", RegexOptions.IgnoreCase)]
    private static partial Regex authorization();

    [GeneratedRegex(@"\beyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+(\.[A-Za-z0-9_-]*)?")]
    private static partial Regex jsonWebToken();

    [GeneratedRegex(@"password|passwd|^pwd$|secret|token$|api[_-]?key|access[_-]?key|account[_-]?key|credential|connection[_-]?string|^authorization$|^cookie$", RegexOptions.IgnoreCase)]
    private static partial Regex secretName();

    /// <summary>Whether a member of this name holds a credential, going by the name.</summary>
    public static bool IsSecretName(string name) => secretName().IsMatch(name);

    public static string Text(string text)
    {
        text = userInfo().Replace(text, $"://{Mask}@");
        text = authorization().Replace(text, $"$1 {Mask}");
        text = jsonWebToken().Replace(text, Mask);
        text = credential().Replace(text, $"$1$2{Mask}");
        text = account().Replace(text, $"$1$2{Mask}");
        text = login().Replace(text, $"$1 {Mask}");
        return connectionString().Replace(text, $"$1={Mask}");
    }

    /// <summary>Mask every string under <paramref name="node" />, and the whole value of a member whose name says it is a credential.</summary>
    public static void Apply(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject members:
                foreach (var (name, value) in members.ToList())
                {
                    if (value is not null && IsSecretName(name)) members[name] = Mask;
                    else if (masked(value) is { } text) members[name] = text;
                    else Apply(value);
                }

                break;

            case JsonArray items:
                for (var i = 0; i < items.Count; i++)
                {
                    if (masked(items[i]) is { } text) items[i] = text;
                    else Apply(items[i]);
                }

                break;
        }
    }

    // The masked text, or null when the value is not a string or needs no mask
    private static string? masked(JsonNode? node)
    {
        if (node is not JsonValue value || !value.TryGetValue<string>(out var text)) return null;

        var result = Text(text);
        return result == text ? null : result;
    }

    /// <summary>
    /// An exception as a capture writes it: the type of each exception in the chain, and the message only of one the
    /// database driver, the socket or a timeout raised. Any other message may quote the application's data.
    /// </summary>
    public static string Describe(Exception exception, bool includeData)
    {
        var parts = new List<string>();
        for (var e = exception is AggregateException { InnerExceptions.Count: 1 } one ? one.InnerException : exception; e is not null; e = e.InnerException)
        {
            var infrastructure = e is System.Data.Common.DbException or System.Net.Sockets.SocketException or TimeoutException;
            parts.Add(includeData || infrastructure ? $"{e.GetType().Name}: {e.Message}" : e.GetType().Name);
        }

        return string.Join(" <- ", parts);
    }
}

/// <summary>
/// GH-7084. An event's or a document's data as JSON, for a host that asked for it, with every <c>[Pii]</c> member and
/// every member named like a credential masked.
/// </summary>
internal static class CaptureData
{
    private static readonly JsonSerializerOptions options = new()
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver { Modifiers = { maskMembers } },
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
        Converters = { new JsonStringEnumConverter() },
        IncludeFields = true,
        MaxDepth = 32
    };

    public static JsonNode? Node(object? value)
    {
        if (value is null) return null;

        try
        {
            return hidesPii(value.GetType()) ? CaptureMasking.Mask : JsonSerializer.SerializeToNode(value, value.GetType(), options);
        }
        catch (Exception e)
        {
            return $"could not be written as JSON: {e.GetType().Name}";
        }
    }

    private static void maskMembers(JsonTypeInfo info)
    {
        if (info.Kind != JsonTypeInfoKind.Object) return;

        foreach (var property in info.Properties)
        {
            if (property.IsExtensionData || property.AttributeProvider is not MemberInfo member) continue;

            // Marten can store with Newtonsoft.Json, whose [JsonIgnore] System.Text.Json does not read
            if (member.GetCustomAttributes(true).Any(x => x.GetType().FullName == "Newtonsoft.Json.JsonIgnoreAttribute"))
            {
                property.ShouldSerialize = (_, _) => false;
                continue;
            }

            var ownConverter = property.CustomConverter is not null || member.IsDefined(typeof(JsonConverterAttribute), true);
            if (isPii(member) || CaptureMasking.IsSecretName(member.Name) || hidesPii(property.PropertyType)
                || (ownConverter && hasPii(property.PropertyType)))
            {
                property.CustomConverter = (JsonConverter)Activator.CreateInstance(typeof(MaskedConverter<>).MakeGenericType(property.PropertyType))!;
            }
        }
    }

    // [Pii] on the property or field, or on the record's or constructor's parameter of that name
    private static bool isPii(MemberInfo member)
        => Attribute.IsDefined(member, typeof(PiiAttribute), true)
           || (member.DeclaringType?.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance) ?? [])
           .SelectMany(x => x.GetParameters())
           .Any(x => string.Equals(x.Name, member.Name, StringComparison.OrdinalIgnoreCase) && x.IsDefined(typeof(PiiAttribute), true));

    private static bool hasPii(Type type)
        => type.GetMembers(BindingFlags.Public | BindingFlags.Instance).Any(x => x is PropertyInfo or FieldInfo && isPii(x));

    // A type written by a converter of its own never shows its members here, so its [Pii] ones cannot be masked one by one
    private static bool hidesPii(Type type)
    {
        if (type.IsArray) return hidesPii(type.GetElementType()!);
        if (type.IsGenericType && type.GetGenericArguments().Any(hidesPii)) return true;
        return type.IsDefined(typeof(JsonConverterAttribute), true) && hasPii(type);
    }

    private sealed class MaskedConverter<T> : JsonConverter<T>
    {
        public override bool HandleNull => true;

        public override T? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            => throw new NotSupportedException("A soak capture is only ever written");

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            if (value is null) writer.WriteNullValue();
            else writer.WriteStringValue(CaptureMasking.Mask);
        }
    }
}
