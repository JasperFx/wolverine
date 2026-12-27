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
    internal AzureEventHub(AzureEventHubsTransport parent, string hubName, EndpointRole role = EndpointRole.Application)
        : base(new Uri($"{parent.Protocol}://{AzureEventHubsTransport.HubHost}/{hubName}"), role)
    {
        Parent = parent;
        HubName = hubName;
        EndpointName = hubName;
        BrokerRole = "hub";
    }

    [IgnoreDescription]
    internal AzureEventHubsTransport Parent { get; }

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
    internal EventPosition StartingPosition { get; set; } = EventPosition.Latest;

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

    /// <summary>
    /// Send messages that fail for good to the transport's dead letter hub instead of Wolverine's own dead letter storage
    /// </summary>
    public bool NativeDeadLetterQueueEnabled { get; set; }

    // The dead letter hub's own listener would send whatever fails there straight back to itself
    internal bool UsesDeadLetterHub => NativeDeadLetterQueueEnabled && Parent.DeadLetterHub != this;

    public override DeadLetterStorageMode DeadLetterStorage => UsesDeadLetterHub
        ? DeadLetterStorageMode.Native
        : DeadLetterStorageMode.Durable;

    /// <summary>
    /// Group received messages by the key they were sent with. See
    /// <see cref="AzureEventHubListenerConfiguration.ProcessConcurrentlyByKey" />
    /// </summary>
    internal bool GroupByKey { get; set; }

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
            runtime.LoggerFactory.CreateLogger<EventHubListener>(), runtime.DurabilitySettings.DrainTimeout,
            runtime.DurabilitySettings.Clock, UsesDeadLetterHub ? new DeadLetters(buildDeadLetterSender(runtime), runtime) : null);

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

    /// <summary>
    /// Only for the durable receiver. The buffered one takes every event for finished as soon as it has arrived, and
    /// would drop it if the dead letter hub refused it. Here the event is still unfinished, so the listener keeps it
    /// </summary>
    public override bool TryBuildDeadLetterSender(IWolverineRuntime runtime, out ISender? deadLetterSender)
    {
        deadLetterSender = UsesDeadLetterHub && Mode == EndpointMode.Durable ? buildDeadLetterSender(runtime) : null;
        return deadLetterSender != null;
    }

    private DeadLetterHubSender buildDeadLetterSender(IWolverineRuntime runtime)
    {
        // The dead letter hub's mapper, whatever this hub uses: raw JSON would leave out what went wrong
        var hub = Parent.DeadLetterHub;
        hub.EnvelopeMapper ??= hub.BuildMapper(runtime);

        // Not cancelled on shutdown, so that a message which fails while the application stops is not lost
        return new DeadLetterHubSender(new InlineEventHubSender(hub, hub.EnvelopeMapper, Parent.ProducerFor(hub.HubName),
            CancellationToken.None));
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
    /// What went wrong with the latest send to this hub, if it failed
    /// </summary>
    internal EventHubProblems SendProblems { get; } = new(TimeProvider.System);

    /// <summary>
    /// Does this hub exist? Opens the links to it that this application uses and nothing more, so an identity that may
    /// only listen, or only send, can run this. Azure does not tell whether the consumer group exists. For that, see
    /// <see cref="AzureEventHubsConfiguration.VerifyConsumerGroups" />
    /// </summary>
    public async ValueTask<bool> CheckAsync()
    {
        if (IsListener && !await CheckListeningAsync()) return false;
        if (IsListener && !Subscriptions.Any()) return true;

        return await CheckSendingAsync();
    }

    internal async Task<bool> CheckListeningAsync()
    {
        await using var receiver = Parent.CreateReceiver(this, checkRetries());

        try
        {
            await receiver.ReceiveBatchAsync(1, 100.Milliseconds());
            return true;
        }
        catch (EventHubsException e) when (e.Reason is EventHubsException.FailureReason.ConsumerDisconnected
                                               or EventHubsException.FailureReason.QuotaExceeded)
        {
            // Others are reading it, so it exists
            return true;
        }
        catch (EventHubsException e) when (e.Reason == EventHubsException.FailureReason.ResourceNotFound)
        {
            return false;
        }
        catch (UnauthorizedAccessException e)
        {
            throw new EventHubRefusedException("listen to", HubName, e);
        }
    }

    internal async Task<bool> CheckSendingAsync()
    {
        // Not the shared producer: once that has a link it answers without asking the service
        await using var producer = Parent.CreateProducer(HubName, new EventHubProducerClientOptions
        {
            ConnectionOptions = Parent.ProducerOptions.ConnectionOptions,
            RetryOptions = checkRetries()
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
        catch (UnauthorizedAccessException e)
        {
            throw new EventHubRefusedException("send to", HubName, e);
        }
    }

    // The SDK also retries refused access, which can take 18 seconds with its defaults
    private static EventHubsRetryOptions checkRetries() => new() { MaximumRetries = 1, TryTimeout = 15.Seconds() };

    public override async ValueTask InitializeAsync(ILogger logger)
    {
        if (Parent.AutoProvision)
        {
            if (!await CheckAsync())
            {
                throw new InvalidOperationException(
                    $"Event hub '{HubName}' does not exist in {Parent.DescribeEndpoint()}, and Wolverine cannot create it. Create it in Azure first{(IsListener ? $". The emulator also reports this when the hub has no consumer group '{EffectiveConsumerGroup}'" : "")}");
            }

            await SetupAsync(logger);
        }

        if (IsListener && Parent.ConsumerGroupVerifier is { } verifier) await verifier.VerifyAsync(this, logger);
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
