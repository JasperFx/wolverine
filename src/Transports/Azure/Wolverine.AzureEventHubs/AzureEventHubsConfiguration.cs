using Azure.Messaging.EventHubs.Producer;
using Wolverine.Transports;

namespace Wolverine.AzureEventHubs;

public class AzureEventHubsConfiguration : BrokerExpression<AzureEventHubsTransport, AzureEventHub, AzureEventHub,
    AzureEventHubListenerConfiguration, AzureEventHubSubscriberConfiguration, AzureEventHubsConfiguration>
{
    public AzureEventHubsConfiguration(AzureEventHubsTransport transport, WolverineOptions options) : base(transport, options)
    {
    }

    protected override AzureEventHubListenerConfiguration createListenerExpression(AzureEventHub listenerEndpoint)
    {
        return new AzureEventHubListenerConfiguration(listenerEndpoint);
    }

    protected override AzureEventHubSubscriberConfiguration createSubscriberExpression(AzureEventHub subscriberEndpoint)
    {
        return new AzureEventHubSubscriberConfiguration(subscriberEndpoint);
    }

    /// <summary>
    /// Customize the options of every Event Hubs producer client Wolverine creates, such as its transport type, proxy
    /// and retries
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public AzureEventHubsConfiguration ConfigureProducer(Action<EventHubProducerClientOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        configure(Transport.ProducerOptions);
        return this;
    }
}
