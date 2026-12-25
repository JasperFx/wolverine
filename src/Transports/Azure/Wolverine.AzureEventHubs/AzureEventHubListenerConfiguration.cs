using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;

namespace Wolverine.AzureEventHubs;

public class AzureEventHubListenerConfiguration : InteroperableListenerConfiguration<
    AzureEventHubListenerConfiguration, AzureEventHub, IEventHubEnvelopeMapper, EventHubEnvelopeMapper>
{
    public AzureEventHubListenerConfiguration(AzureEventHub endpoint) : base(endpoint)
    {
    }

    public AzureEventHubListenerConfiguration(Func<AzureEventHub> source) : base(source)
    {
    }
}
