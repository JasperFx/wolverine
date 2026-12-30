using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ImTools;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;

namespace Wolverine.Actors;

/// <summary>
///     GH-7106. The one place that writes and reads the message of a reminder, as the JSON kept in the reminder tables.
///     That JSON has always been System.Text.Json's own defaults (the property names as they are in C#, matched exactly),
///     whatever the application's message serializer is set to, and rows outlive an upgrade in both directions. So the
///     settings never change here. Only where the message type's metadata comes from does: from reflection, as always,
///     or from the JsonTypeInfo the application registered where there is no reflection to use, as in a Native AOT publish
/// </summary>
internal sealed class ActorReminderBodies
{
    /// <summary>What reminders were always written and read with</summary>
    public static readonly ActorReminderBodies Default = new(defaultOptions(), null);

    private readonly JsonSerializerOptions _options;
    private readonly IJsonTypeInfoResolver? _registered;

    // Per message type, for metadata the application registered
    private ImHashMap<Type, JsonTypeInfo> _writers = ImHashMap<Type, JsonTypeInfo>.Empty;

    private ActorReminderBodies(JsonSerializerOptions options, IJsonTypeInfoResolver? registered)
    {
        _options = options;
        _registered = registered;
    }

    public static ActorReminderBodies For(ActorOptions actors)
    {
        if (JsonSerializer.IsReflectionEnabledByDefault && !actors.ReflectionBasedJsonIsOffForTesting) return Default;

        var registered = actors.Parent.ToSerializerDictionary().TryGetValue(EnvelopeConstants.JsonContentType, out var json)
            ? (json as SystemTextJsonSerializer)?.Options.TypeInfoResolver
            : null;

        // Only the application's metadata. Its naming policy, its encoder and its converters are for its messages on the
        // wire: a node on an earlier version could not read a reminder written with them
        return registered == null
            ? Default
            : new ActorReminderBodies(new JsonSerializerOptions { TypeInfoResolver = registered }, registered);
    }

    // For a message type nothing has metadata for, GetTypeInfo() throws an exception that names it
    public string Write(object message) => JsonSerializer.Serialize(message, writerFor(message.GetType()));

    public object? Read(string body, Type messageType) => JsonSerializer.Deserialize(body, _options.GetTypeInfo(messageType));

    private JsonTypeInfo writerFor(Type messageType)
    {
        if (_registered == null) return _options.GetTypeInfo(messageType);
        if (_writers.TryFind(messageType, out var writer)) return writer;

        var keys = new HashSet<Type>();
        findEnumKeys(messageType, keys, []);

        var options = new JsonSerializerOptions { TypeInfoResolver = _registered };
        options.Converters.Add(new EnumAsNumber(keys));
        writer = options.GetTypeInfo(messageType);

        // Two at once make the same thing twice, and either will do
        _writers = _writers.AddOrUpdate(messageType, writer);
        return writer;
    }

    private void findEnumKeys(Type type, HashSet<Type> keys, HashSet<Type> seen)
    {
        if (!seen.Add(type) || !_options.TryGetTypeInfo(type, out var info)) return;

        if (info.KeyType is { IsEnum: true } key) keys.Add(key);
        if (info.ElementType is { } element) findEnumKeys(element, keys, seen);
        foreach (var property in info.Properties) findEnumKeys(property.PropertyType, keys, seen);
    }

    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Resolves by reflection only where reflection-based JSON is on. A trimmed or native application has it off, and For() uses the JsonTypeInfo it registered")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Resolves by reflection only where reflection-based JSON is on. A trimmed or native application has it off, and For() uses the JsonTypeInfo it registered")]
    private static JsonSerializerOptions defaultOptions() => JsonSerializerOptions.Default;

    /// <summary>
    ///     Writes an enum as System.Text.Json does by default, as its number. A source generated context can set
    ///     <c>UseStringEnumConverter</c>, which makes the enum's name part of the metadata itself, and an earlier version
    ///     cannot read the name. Its metadata reads both, so this only ever writes. For any enum type, because a converter
    ///     closed over one type could not be made at runtime in a native image. The price is that it cannot write the
    ///     keys of a dictionary, so an enum type the message has as a key is left to the context
    /// </summary>
    private sealed class EnumAsNumber(HashSet<Type> keys) : JsonConverter<object>
    {
        // A nullable enum too, because the metadata of one takes no converter but its own enum type's.
        // A converter named on the enum type has always been used, for a reminder as well
        public override bool CanConvert(Type type)
        {
            var enumType = Nullable.GetUnderlyingType(type) ?? type;
            return enumType.IsEnum && !keys.Contains(enumType) &&
                   !enumType.IsDefined(typeof(JsonConverterAttribute), false);
        }

        public override object Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            throw new NotSupportedException();

        public override void Write(Utf8JsonWriter writer, object value, JsonSerializerOptions options)
        {
            if (Type.GetTypeCode(value.GetType()) is TypeCode.Byte or TypeCode.UInt16 or TypeCode.UInt32 or TypeCode.UInt64)
            {
                writer.WriteNumberValue(Convert.ToUInt64(value, CultureInfo.InvariantCulture));
            }
            else
            {
                writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
            }
        }
    }
}
