using System.Globalization;
using System.Text;
using Azure.Messaging.EventHubs;

namespace Wolverine.AzureEventHubs.Internal;

/// <summary>
/// Reads what other applications put on an event, including those that write to the hub with a Kafka client
/// </summary>
internal static class EventHubInterop
{
    internal const string KafkaKeyProperty = "x-opt-kafka-key";

    /// <summary>
    /// A property as text. Every header of a Kafka client arrives as untyped bytes
    /// </summary>
    public static string? ReadValue(object? value)
    {
        return value switch
        {
            null => null,
            string text => text,
            byte[] bytes => Encoding.UTF8.GetString(bytes),
            ArraySegment<byte> bytes => Encoding.UTF8.GetString(bytes),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }

    public static string? ReadProperty(EventData data, string key)
    {
        return data.Properties.TryGetValue(key, out var value) ? ReadValue(value) : null;
    }

    /// <summary>
    /// The key the event was sent with. Azure was seen to copy the key of a Kafka record to the partition key, but
    /// Microsoft's documentation says it does not, so the property that always has it is read as well
    /// </summary>
    public static string? KeyOf(EventData data)
    {
        return data.PartitionKey ??
               (data.SystemProperties.TryGetValue(KafkaKeyProperty, out var key) ? ReadValue(key) : null);
    }
}
