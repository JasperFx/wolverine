using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Consumer;
using Azure.Messaging.EventHubs.Producer;
using JasperFx.Core;
using JasperFx.Descriptors;
using Microsoft.Extensions.Logging;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Sending;

namespace Wolverine.AzureEventHubs;

/// <summary>
/// One Azure event hub
/// </summary>
public class AzureEventHub : Endpoint<IEventHubEnvelopeMapper, EventHubEnvelopeMapper>, IBrokerEndpoint
{
    public AzureEventHub(AzureEventHubsTransport parent, string hubName, EndpointRole role = EndpointRole.Application)
        : base(new Uri($"{parent.Protocol}://{AzureEventHubsTransport.HubHost}/{hubName}"), role)
    {
        Parent = parent;
        HubName = hubName;
        EndpointName = hubName;
        BrokerRole = "hub";
    }

    [IgnoreDescription]
    public AzureEventHubsTransport Parent { get; }

    public string HubName { get; }

    /// <summary>
    /// This listener's consumer group. Null for the transport's default
    /// </summary>
    public string? ConsumerGroup { get; set; }

    internal string EffectiveConsumerGroup => ConsumerGroup ?? Parent.ConsumerGroup;

    /// <summary>
    /// Where to begin in a partition that has no checkpoint yet. Latest means the end of the partition as of the first
    /// time this consumer group started listening
    /// </summary>
    [IgnoreDescription]
    public EventPosition StartingPosition { get; set; } = EventPosition.Latest;

    /// <summary>
    /// When to save this listener's position. The default is once per <see cref="CheckpointInterval" />
    /// </summary>
    public CheckpointMode CheckpointMode { get; set; } = CheckpointMode.BatchInterval;

    /// <summary>
    /// How many events finish on a partition between checkpoints in <see cref="CheckpointMode.BatchCount" />. Default 100
    /// </summary>
    public int CheckpointBatchCount { get; set; } = 100;

    /// <summary>
    /// The time between checkpoints in <see cref="CheckpointMode.BatchInterval" />. Default 5 seconds
    /// </summary>
    public TimeSpan CheckpointInterval { get; set; } = 5.Seconds();

    /// <summary>
    /// The most events to take from a partition at once. Default 100
    /// </summary>
    public int MaximumMessagesToReceive { get; set; } = 100;

    // See EventHubSending.PartitionKeyFor
    internal override bool KeysSendsByGroupId => true;

    // An event no checkpoint has passed is read again
    internal override bool RedeliversUnacknowledged => true;
    internal override bool BufferedListenerSettlesAfterHandling => true;

    protected override EventHubEnvelopeMapper buildMapper(IWolverineRuntime runtime)
    {
        return new EventHubEnvelopeMapper(this);
    }

    public override async ValueTask<IListener> BuildListenerAsync(IWolverineRuntime runtime, IReceiver receiver)
    {
        EnvelopeMapper ??= BuildMapper(runtime);

        var listener = new EventHubListener(this, EnvelopeMapper, receiver,
            runtime.LoggerFactory.CreateLogger<EventHubListener>(), runtime.DurabilitySettings.DrainTimeout);

        try
        {
            await listener.StartAsync(runtime.Cancellation);
            return listener;
        }
        catch (Exception)
        {
            await listener.DisposeAsync();
            throw;
        }
    }

    protected override ISender CreateSender(IWolverineRuntime runtime)
    {
        EnvelopeMapper ??= BuildMapper(runtime);

        var producer = Parent.ProducerFor(HubName);
        if (SendsInline)
        {
            return new InlineEventHubSender(this, EnvelopeMapper, producer, runtime.Cancellation);
        }

        var logger = runtime.LoggerFactory.CreateLogger<EventHubSenderProtocol>();
        return new BatchedSender(this,
            new EventHubSenderProtocol(this, EnvelopeMapper, producer, logger, runtime.Cancellation),
            runtime.Cancellation, logger);
    }

    /// <summary>
    /// Does this hub exist? Opens a link to it without sending anything, which needs only the right to send
    /// </summary>
    public async ValueTask<bool> CheckAsync()
    {
        // Not the shared producer: once that has a link it answers without asking the service
        await using var producer = Parent.CreateProducer(HubName, new EventHubProducerClientOptions
        {
            ConnectionOptions = Parent.ProducerOptions.ConnectionOptions,
            RetryOptions = new EventHubsRetryOptions { MaximumRetries = 1, TryTimeout = 15.Seconds() }
        });

        try
        {
            using var batch = await producer.CreateBatchAsync();
            return true;
        }
        catch (EventHubsException e) when (e.Reason == EventHubsException.FailureReason.ResourceNotFound)
        {
            return false;
        }
    }

    public override async ValueTask InitializeAsync(ILogger logger)
    {
        if (Parent.AutoProvision) await SetupAsync(logger);
    }

    /// <summary>
    /// Creates the checkpoint container if this hub is listened to. Wolverine never creates the hub itself: that takes
    /// Azure Resource Manager, not an Event Hubs connection
    /// </summary>
    public async ValueTask SetupAsync(ILogger logger)
    {
        if (!IsListener || Parent.CheckpointContainer is not { } container) return;

        // Asked first, because an identity that may only use the container is refused when it tries to create it
        if (await container.ExistsAsync()) return;

        await container.CreateIfNotExistsAsync();
        logger.LogInformation("Created the blob container {Container} for Azure Event Hubs checkpoints", container.Name);
    }

    // The checkpoints are not Wolverine's to delete either: without them every listener would start over
    public ValueTask TeardownAsync(ILogger logger) => ValueTask.CompletedTask;
}
