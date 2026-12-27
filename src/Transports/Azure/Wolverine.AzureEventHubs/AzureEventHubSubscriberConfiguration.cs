using System.Text.Json;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime.Serialization;

namespace Wolverine.AzureEventHubs;

public class AzureEventHubSubscriberConfiguration : InteroperableSubscriberConfiguration<
    AzureEventHubSubscriberConfiguration, AzureEventHub, IEventHubEnvelopeMapper, EventHubEnvelopeMapper>
{
    internal AzureEventHubSubscriberConfiguration(AzureEventHub endpoint) : base(endpoint)
    {
    }

    /// <summary>
    /// Send only the JSON of each message, for applications that do not use Wolverine
    /// </summary>
    /// <param name="options">How to write the JSON. The default is Wolverine's: camel case</param>
    /// <returns></returns>
    public AzureEventHubSubscriberConfiguration PublishRawJson(JsonSerializerOptions? options = null)
    {
        if (options != null) add(e => e.DefaultSerializer = new SystemTextJsonSerializer(options));

        // (e, _) would pick the overload that customizes the default mapper, and drop this one
        return UseInterop((_, e) => new RawJsonMapper(e));
    }
}
