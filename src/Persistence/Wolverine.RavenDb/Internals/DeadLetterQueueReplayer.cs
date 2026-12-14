using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Raven.Client.Documents;
using Raven.Client.Documents.DataArchival;
using Raven.Client.Documents.Subscriptions;
using Raven.Client.Exceptions;
using Raven.Client.Exceptions.Documents.Subscriptions;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;

namespace Wolverine.RavenDb.Internals;

public class DeadLetterQueueReplayer : BackgroundService
{
    private const string SubscriptionName = "WolverineDeadLetterReplay";
    private readonly IDocumentStore _store;
    private readonly IWolverineRuntime _runtime;
    private readonly ILogger<DeadLetterQueueReplayer> _logger;
    private readonly RavenDbMessageStore _messageStore;

    public DeadLetterQueueReplayer(IDocumentStore store, IWolverineRuntime runtime)
    {
        _store = store;
        _runtime = runtime;
        _logger = _runtime.LoggerFactory.CreateLogger<DeadLetterQueueReplayer>();
        _messageStore = new RavenDbMessageStore(_store, runtime.Options);
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // GH-4569: replaying a dead letter re-runs a production message, which a warm-up node never does.
        // GH-5601: nor a node without the Messaging workload, such as an HTTP-only node
        if (_runtime.Options.Durability.NodeRole == NodeRole.Warmup) return;
        if (!_runtime.Options.Durability.Workloads.HasFlag(NodeWorkloads.Messaging)) return;

        var definition = new SubscriptionCreationOptions<DeadLetterMessage>
        {
            Name = SubscriptionName,
            Filter = x => x.Replayable,
            ArchivedDataProcessingBehavior = ArchivedDataProcessingBehavior.ExcludeArchived
        }.ToSubscriptionCreationOptions(_store.Conventions);

        var state = await readStateAsync(cancellationToken);
        if (state == null)
        {
            try
            {
                await _store.Subscriptions.CreateAsync(definition, token: cancellationToken);
            }
            catch (RavenException) when (!cancellationToken.IsCancellationRequested)
            {
                // A competing host may have won the create. Raven reports duplicate names
                // as a generic RavenException. Only accept a verified subscription.
                state = await readStateAsync(cancellationToken);
                if (state == null) throw;
            }
        }

        if (state != null)
        {
            if (state.Query.ReplaceLineEndings() != definition.Query.ReplaceLineEndings() ||
                state.ArchivedDataProcessingBehavior != definition.ArchivedDataProcessingBehavior)
            {
                throw new InvalidOperationException(
                    $"RavenDB subscription '{SubscriptionName}' does not match the Wolverine dead letter replay definition.");
            }

            if (state.Disabled)
            {
                _logger.LogWarning("RavenDB subscription {SubscriptionName} is disabled. Dead letter replay will not start", SubscriptionName);
                return;
            }
        }

        await base.StartAsync(cancellationToken);
    }

    private async Task<SubscriptionState?> readStateAsync(CancellationToken token)
    {
        try
        {
            return await _store.Subscriptions.GetSubscriptionStateAsync(SubscriptionName, token: token);
        }
        catch (SubscriptionDoesNotExistException)
        {
            return null;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, _runtime.Cancellation);
        var options = new SubscriptionWorkerOptions(SubscriptionName)
        {
            Strategy = SubscriptionOpeningStrategy.WaitForFree
        };

        while (!cancellation.IsCancellationRequested)
        {
            try
            {
                await using var worker = _store.Subscriptions.GetSubscriptionWorker<DeadLetterMessage>(options);
                await worker.Run(batch => processBatchAsync(batch, cancellation.Token), cancellation.Token);
                return;
            }
            catch (Exception) when (cancellation.IsCancellationRequested)
            {
                // Raven can report a cancelled TCP read as an IOException during shutdown.
                return;
            }
            catch (SubscriberErrorException e)
            {
                // Raven closes the worker without acknowledging a failed batch. Reconnect
                // to pick up the current versions of the documents, including any edits.
                _logger.LogError(e, "Failed to replay dead letters. Retrying subscription {SubscriptionName}", SubscriptionName);
                await Task.Delay(options.TimeToWaitBeforeConnectionRetry, cancellation.Token);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "RavenDB dead letter replay subscription {SubscriptionName} stopped", SubscriptionName);
                return;
            }
        }
    }

    private async Task processBatchAsync(SubscriptionBatch<DeadLetterMessage> batch, CancellationToken token)
    {
        using var session = batch.OpenAsyncSession();
        // Insert only if the inbox identity is free and delete only the delivered
        // version. A concurrent edit, archive or completed replay invalidates the move.
        session.Advanced.UseOptimisticConcurrency = true;

        foreach (var item in batch.Items)
        {
            var letter = item.Result;
            if (letter.ArchivedAt != null || !letter.Replayable) continue;

            var envelope = EnvelopeSerializer.Deserialize(letter.Body);
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = 0;
            envelope.Attempts = 0;
            var incoming = new IncomingMessage(envelope, _messageStore);
            await session.StoreAsync(incoming, token);
            session.Delete(letter);
        }

        await session.SaveChangesAsync(token);
    }
}
