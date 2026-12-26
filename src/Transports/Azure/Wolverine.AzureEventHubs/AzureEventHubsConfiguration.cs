using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Producer;
using Azure.Storage.Blobs;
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
    /// Keep checkpoints in Azure Blob Storage. Required to listen, not to send. The container has to exist, unless
    /// <c>AutoProvision()</c> or resource setup may create it
    /// </summary>
    /// <param name="container"></param>
    /// <returns></returns>
    public AzureEventHubsConfiguration CheckpointToBlobStorage(BlobContainerClient container)
    {
        ArgumentNullException.ThrowIfNull(container);
        Transport.CheckpointContainer = container;
        Transport.CheckpointStore = new BlobCheckpointStore(container);
        return this;
    }

    /// <summary>
    /// Keep checkpoints in a store of your own, in place of Azure Blob Storage. The store must be shared by every node
    /// </summary>
    /// <param name="store"></param>
    /// <returns></returns>
    public AzureEventHubsConfiguration CheckpointTo(CheckpointStore store)
    {
        ArgumentNullException.ThrowIfNull(store);
        Transport.CheckpointContainer = null;
        Transport.CheckpointStore = store;
        return this;
    }

    /// <summary>
    /// The consumer group for every listener that does not name its own, in place of <c>$Default</c>. Two different
    /// applications must not share one: they would each get only part of the events. Create the group first, because
    /// Azure does not report one that is missing
    /// </summary>
    /// <param name="consumerGroup"></param>
    /// <returns></returns>
    public AzureEventHubsConfiguration ConsumerGroup(string consumerGroup)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(consumerGroup);
        Transport.ConsumerGroup = consumerGroup;
        return this;
    }

    /// <summary>
    /// Customize the event processor behind every listener, such as how fast it takes over the partitions of a node that
    /// died. Wolverine sets the starting position itself: use BeginAtEarliest() and its siblings on the listener
    /// </summary>
    /// <param name="configure"></param>
    /// <returns></returns>
    public AzureEventHubsConfiguration ConfigureProcessor(Action<EventProcessorOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        Transport.ProcessorConfigurations.Add(configure);
        return this;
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
