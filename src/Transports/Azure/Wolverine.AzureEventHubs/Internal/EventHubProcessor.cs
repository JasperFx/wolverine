using Azure;
using Azure.Core;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;

namespace Wolverine.AzureEventHubs.Internal;

internal interface IEventHubProcessorHandler
{
    void PartitionAssigned(string partitionId);
    void PartitionLost(string partitionId, ProcessingStoppedReason reason);

    /// <summary>
    /// Must not throw: the SDK would restart the partition from its last checkpoint, at once and without end
    /// </summary>
    Task ProcessAsync(IReadOnlyList<EventData> events, string partitionId, CancellationToken token);

    void Failed(Exception exception, string? partitionId, string operation);
}

/// <summary>
/// The SDK's processor: it balances partitions between nodes and reads them. Everything else is up to its handler
/// </summary>
internal sealed class EventHubProcessor : PluggableCheckpointStoreEventProcessor<EventProcessorPartition>
{
    // Set right after construction, before processing starts
    public IEventHubProcessorHandler Handler { get; set; } = null!;

    public EventHubProcessor(CheckpointStore store, int batchSize, string consumerGroup, string connectionString,
        string hubName, EventProcessorOptions options)
        : base(store, batchSize, consumerGroup, connectionString, hubName, options)
    {
    }

    public EventHubProcessor(CheckpointStore store, int batchSize, string consumerGroup, string fullyQualifiedNamespace,
        string hubName, TokenCredential credential, EventProcessorOptions options)
        : base(store, batchSize, consumerGroup, fullyQualifiedNamespace, hubName, credential, options)
    {
    }

    public EventHubProcessor(CheckpointStore store, int batchSize, string consumerGroup, string fullyQualifiedNamespace,
        string hubName, AzureNamedKeyCredential credential, EventProcessorOptions options)
        : base(store, batchSize, consumerGroup, fullyQualifiedNamespace, hubName, credential, options)
    {
    }

    public EventHubProcessor(CheckpointStore store, int batchSize, string consumerGroup, string fullyQualifiedNamespace,
        string hubName, AzureSasCredential credential, EventProcessorOptions options)
        : base(store, batchSize, consumerGroup, fullyQualifiedNamespace, hubName, credential, options)
    {
    }

    protected override Task OnInitializingPartitionAsync(EventProcessorPartition partition,
        CancellationToken cancellationToken)
    {
        Handler.PartitionAssigned(partition.PartitionId);
        return Task.CompletedTask;
    }

    protected override Task OnPartitionProcessingStoppedAsync(EventProcessorPartition partition,
        ProcessingStoppedReason reason, CancellationToken cancellationToken)
    {
        Handler.PartitionLost(partition.PartitionId, reason);
        return Task.CompletedTask;
    }

    protected override Task OnProcessingEventBatchAsync(IEnumerable<EventData> events, EventProcessorPartition partition,
        CancellationToken cancellationToken)
    {
        return Handler.ProcessAsync(events as IReadOnlyList<EventData> ?? events.ToList(), partition.PartitionId,
            cancellationToken);
    }

    protected override Task OnProcessingErrorAsync(Exception exception, EventProcessorPartition? partition,
        string operationDescription, CancellationToken cancellationToken)
    {
        Handler.Failed(exception, partition?.PartitionId, operationDescription);
        return Task.CompletedTask;
    }
}
