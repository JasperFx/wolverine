using Azure;
using Azure.Core;
using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;

namespace Wolverine.AzureEventHubs.Internal;

internal interface IEventHubProcessorHandler
{
    /// <summary>
    /// Called while this node owns the partition, before the SDK looks up its checkpoint. When this throws, the SDK
    /// reports the failure, reads nothing, and tries the partition again later
    /// </summary>
    Task PartitionAssignedAsync(string partitionId, CancellationToken token);
    void PartitionLost(string partitionId, ProcessingStoppedReason reason);

    /// <summary>
    /// Must not throw: the SDK would restart the partition from its last checkpoint, at once and without end
    /// </summary>
    Task ProcessAsync(IReadOnlyList<EventData> events, string partitionId, CancellationToken token);

    void Failed(Exception exception, string? partitionId, string operation);

    EventHubProblems Problems { get; }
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

    // The next three run in every balancing pass, which makes them the pulse of a listener whose hub is quiet

    protected override async Task<string[]> ListPartitionIdsAsync(EventHubConnection connection,
        CancellationToken cancellationToken)
    {
        return await watchAsync(EventHubActivity.ReadHub,
            () => base.ListPartitionIdsAsync(connection, cancellationToken), cancellationToken);
    }

    protected override async Task<IEnumerable<EventProcessorPartitionOwnership>> ListOwnershipAsync(
        CancellationToken cancellationToken)
    {
        var ownership = await watchAsync(EventHubActivity.ShareOwnership,
            async () => (await base.ListOwnershipAsync(cancellationToken)).ToList(), cancellationToken);

        Handler.Problems.KeepOnlyPartitions(ownership.Where(x => x.OwnerIdentifier == Identifier)
            .Select(x => x.PartitionId).ToHashSet());
        return ownership;
    }

    protected override Task<IEnumerable<EventProcessorPartitionOwnership>> ClaimOwnershipAsync(
        IEnumerable<EventProcessorPartitionOwnership> desiredOwnership, CancellationToken cancellationToken)
    {
        return watchAsync(EventHubActivity.ShareOwnership,
            () => base.ClaimOwnershipAsync(desiredOwnership, cancellationToken), cancellationToken);
    }

    private async Task<T> watchAsync<T>(EventHubActivity activity, Func<Task<T>> action, CancellationToken token)
    {
        try
        {
            var result = await action();
            Handler.Problems.Succeeded(activity);
            return result;
        }
        catch (Exception e) when (!token.IsCancellationRequested)
        {
            Handler.Problems.Failed(activity, null, e);
            throw;
        }
    }

    protected override Task OnInitializingPartitionAsync(EventProcessorPartition partition,
        CancellationToken cancellationToken)
    {
        return Handler.PartitionAssignedAsync(partition.PartitionId, cancellationToken);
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
