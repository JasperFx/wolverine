using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;

namespace Wolverine.AzureEventHubs;

public class AzureEventHubSubscriberConfiguration : InteroperableSubscriberConfiguration<
    AzureEventHubSubscriberConfiguration, AzureEventHub, IEventHubEnvelopeMapper, EventHubEnvelopeMapper>
{
    public AzureEventHubSubscriberConfiguration(AzureEventHub endpoint) : base(endpoint)
    {
    }
}
