using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Raven.Client.Documents;
using Raven.Client.Documents.Conventions;
using Raven.Client.Documents.DataArchival;
using Raven.Client.Documents.Operations.OngoingTasks;
using Raven.Client.Documents.Subscriptions;
using Raven.Client.Exceptions;
using Raven.Client.Exceptions.Documents.Subscriptions;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.RavenDb.Internals;

public class DeadLetterQueueReplayer : BackgroundService
{
    private const string SubscriptionName = RavenDbDeadLetterReplayOptions.SubscriptionName;
    private static readonly Regex _whitespace = new(@"\s+", RegexOptions.Compiled);

    private readonly IDocumentStore _store;
    private readonly IWolverineRuntime _runtime;
    private readonly ILogger<DeadLetterQueueReplayer> _logger;
    private readonly RavenDbMessageStore _messageStore;
    private readonly RavenDbDeadLetterReplayOptions _options;
    private readonly RavenDbDeadLetterReplayHealth _health;

    // Whether StartAsync already verified the subscription, so the worker can connect without checking again
    private bool _verifiedAtStartup;

    public DeadLetterQueueReplayer(IDocumentStore store, IWolverineRuntime runtime)
        : this(store, runtime, Options.Create(new RavenDbDeadLetterReplayOptions()), new RavenDbDeadLetterReplayHealth())
    {
    }

    public DeadLetterQueueReplayer(IDocumentStore store, IWolverineRuntime runtime,
        IOptions<RavenDbDeadLetterReplayOptions> options, RavenDbDeadLetterReplayHealth health)
    {
        _store = store;
        _runtime = runtime;
        _logger = _runtime.LoggerFactory.CreateLogger<DeadLetterQueueReplayer>();
        _messageStore = new RavenDbMessageStore(_store, runtime.Options);
        _options = options.Value;
        _health = health;
    }

    private enum Readiness
    {
        Ready,
        Disabled,
        Mismatch
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // GH-4569: replaying a dead letter re-runs a production message, which a warm-up node never does.
        // GH-5601: nor a node without the Messaging workload, such as an HTTP-only node
        if (_runtime.Options.Durability.NodeRole == NodeRole.Warmup) return;
        if (!_runtime.Options.Durability.Workloads.HasFlag(NodeWorkloads.Messaging)) return;

        if (_options.RemoveLegacySubscriptionsOnStartup)
        {
            try
            {
                var removed = await RemoveLegacySubscriptionsAsync(_store, cancellationToken);
                foreach (var name in removed)
                {
                    _logger.LogInformation("Deleted the legacy RavenDB dead letter replay subscription {SubscriptionName}", name);
                }
            }
            catch (Exception e) when (!cancellationToken.IsCancellationRequested)
            {
                _logger.LogError(e, "Unable to clean up legacy RavenDB dead letter replay subscriptions");
            }
        }

        // GH-6545. Nothing here fails host startup. A missing subscription is created, but one that is disabled or
        // does not match is left for an operator, and an error (RavenDB unreachable, say) is retried by the worker.
        // The worker keeps checking in every case, so fixing the subscription in RavenDB brings replay back
        // without a restart
        try
        {
            _verifiedAtStartup = await ensureSubscriptionAsync(cancellationToken) == Readiness.Ready;
        }
        catch (Exception e) when (!cancellationToken.IsCancellationRequested)
        {
            _health.RecordFailure(e);
            _logger.LogError(e,
                "Unable to verify the RavenDB dead letter replay subscription {SubscriptionName}. Retrying in the background",
                SubscriptionName);
        }

        await base.StartAsync(cancellationToken);
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        _health.MarkNotRunning();
    }

    internal static SubscriptionCreationOptions BuildDefinition(DocumentConventions conventions)
    {
        return new SubscriptionCreationOptions<DeadLetterMessage>
        {
            Name = SubscriptionName,
            Filter = x => x.Replayable,
            ArchivedDataProcessingBehavior = ArchivedDataProcessingBehavior.ExcludeArchived
        }.ToSubscriptionCreationOptions(conventions);
    }

    internal static bool SameQuery(string? left, string? right)
    {
        static string normalize(string? query) => _whitespace.Replace(query ?? string.Empty, " ").Trim();
        return normalize(left) == normalize(right);
    }

    private async Task<Readiness> ensureSubscriptionAsync(CancellationToken token)
    {
        var definition = BuildDefinition(_store.Conventions);

        var state = await readStateAsync(token);
        if (state == null)
        {
            try
            {
                await _store.Subscriptions.CreateAsync(definition, token: token);
                _health.MarkRunning();
                return Readiness.Ready;
            }
            catch (RavenException) when (!token.IsCancellationRequested)
            {
                // A competing host may have won the create. Raven reports duplicate names
                // as a generic RavenException. Only accept a verified subscription.
                state = await readStateAsync(token);
                if (state == null) throw;
            }
        }

        // GH-6545. A mismatch is logged and replay skipped rather than "fixed" with Subscriptions.UpdateAsync: the
        // reserved name may belong to someone else's subscription, and two Wolverine versions with different
        // definitions would overwrite each other's subscription on every start of a rolling deployment
        if (!SameQuery(state.Query, definition.Query) ||
            state.ArchivedDataProcessingBehavior != definition.ArchivedDataProcessingBehavior)
        {
            var reason =
                $"RavenDB subscription '{SubscriptionName}' does not match the Wolverine dead letter replay definition " +
                $"(query '{definition.Query}', archived data {definition.ArchivedDataProcessingBehavior}). " +
                "Correct or delete the subscription in RavenDB and replay resumes on its own";
            var failures = _health.RecordUnavailable(RavenDbDeadLetterReplayState.DefinitionMismatch, reason);
            if (failures == 1) _logger.LogError("{Reason}", reason);
            return Readiness.Mismatch;
        }

        if (state.Disabled)
        {
            var failures = _health.RecordUnavailable(RavenDbDeadLetterReplayState.SubscriptionDisabled,
                $"RavenDB subscription '{SubscriptionName}' is disabled");
            if (failures == 1)
            {
                _logger.LogWarning(
                    "RavenDB subscription {SubscriptionName} is disabled. Dead letter replay will start once it is enabled",
                    SubscriptionName);
            }

            return Readiness.Disabled;
        }

        _health.MarkRunning();
        return Readiness.Ready;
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
        var token = cancellation.Token;
        var options = new SubscriptionWorkerOptions(SubscriptionName);
        _options.ConfigureWorker?.Invoke(options);
        options.Strategy = SubscriptionOpeningStrategy.WaitForFree;

        var verified = _verifiedAtStartup;
        while (!token.IsCancellationRequested)
        {
            try
            {
                if (!verified && await ensureSubscriptionAsync(token) != Readiness.Ready)
                {
                    // Disabled or mismatched: leave it alone and look again later
                    await Task.Delay(_options.DelayFor(_health.ConsecutiveFailures), token);
                    continue;
                }

                // Whatever ends this attempt, the next one checks the subscription again from the top: a deleted
                // subscription is created again, a disabled one waited out
                verified = false;

                await using var worker = _store.Subscriptions.GetSubscriptionWorker<DeadLetterMessage>(options);
                worker.AfterAcknowledgment += _ =>
                {
                    _health.MarkRunning();
                    return Task.CompletedTask;
                };

                await worker.Run(batch => processBatchAsync(batch, token), token);
                return;
            }
            catch (Exception) when (token.IsCancellationRequested)
            {
                // Raven can report a cancelled TCP read as an IOException during shutdown.
                return;
            }
            catch (Exception e)
            {
                // GH-6545. Every failure is retried with backoff. A SubscriberErrorException is a batch that failed
                // and was not acknowledged: reconnecting picks up the current versions of its documents, including
                // any edits. Anything else (RavenDB unreachable past MaxErroneousPeriod, the subscription deleted or
                // disabled at runtime) used to stop replay until the host restarted
                var failures = _health.RecordFailure(e);
                var delay = _options.DelayFor(failures);
                _logger.LogError(e,
                    "RavenDB dead letter replay subscription {SubscriptionName} failed ({Failures} in a row). Retrying in {Delay}",
                    SubscriptionName, failures, delay);

                try
                {
                    await Task.Delay(delay, token);
                }
                catch (OperationCanceledException)
                {
                    return;
                }
            }
        }
    }

    private async Task processBatchAsync(SubscriptionBatch<DeadLetterMessage> batch, CancellationToken token)
    {
        using var session = batch.OpenAsyncSession();
        // Insert only if the inbox identity is free and delete only the delivered
        // version. A concurrent edit, archive or completed replay invalidates the move.
        session.Advanced.UseOptimisticConcurrency = true;

        var moves = new List<(DeadLetterMessage Letter, IncomingMessage Incoming)>();
        foreach (var item in batch.Items)
        {
            var letter = item.Result;
            if (letter.ArchivedAt != null || !letter.Replayable) continue;

            IncomingMessage incoming;
            try
            {
                incoming = buildIncoming(letter);
            }
            catch (Exception e)
            {
                // GH-6545. One unreadable body used to fail the whole batch, which was then retried forever
                _logger.LogError(e,
                    "Unable to replay dead letter {DeadLetterId} for envelope {EnvelopeId} because its stored envelope could not be read. It stays in the dead letter queue, no longer marked for replay",
                    letter.Id, letter.EnvelopeId);
                skip(letter);
                continue;
            }

            moves.Add((letter, incoming));
        }

        if (moves.Count > 0)
        {
            // GH-6545. The insert-only inbox write fails the whole batch while an inbox identity still exists, as a
            // Handled record kept for idempotency or a message in flight, so look first and leave those behind.
            // Read outside the batch session, which only tracks what this batch writes. A document that turns up
            // between this read and the save still fails the batch, and the retry finds it here
            using var lookup = _store.OpenAsyncSession();
            var existing = await lookup.LoadAsync<IncomingMessage>(moves.Select(x => x.Incoming.Id).Distinct(), token);

            var claimed = new HashSet<string>();
            foreach (var (letter, incoming) in moves)
            {
                if ((existing.TryGetValue(incoming.Id, out var current) && current != null) || !claimed.Add(incoming.Id))
                {
                    _logger.LogWarning(
                        "Unable to replay dead letter {DeadLetterId} for envelope {EnvelopeId} because inbox message {InboxId} already exists. It stays in the dead letter queue, no longer marked for replay; mark it for replay again once that message is gone",
                        letter.Id, letter.EnvelopeId, incoming.Id);
                    skip(letter);
                    continue;
                }

                await session.StoreAsync(incoming, token);
                session.Delete(letter);
            }
        }

        await session.SaveChangesAsync(token);
    }

    private void skip(DeadLetterMessage letter)
    {
        // Cleared in the batch's own session and against the delivered version, so the letter stays in the dead
        // letter queue without reading as pending replay. Marking it for replay again (after fixing its body, say)
        // changes the document, and the subscription delivers it again
        letter.Replayable = false;
        _health.RecordSkipped();
    }

    private IncomingMessage buildIncoming(DeadLetterMessage letter)
    {
        var envelope = EnvelopeSerializer.Deserialize(letter.Body);

        // The inbox row the relational stores' MoveReplayableErrorMessagesToIncomingOperation and CosmosDB write:
        // incoming, owned by any node, no attempts yet, and not scheduled. GH-6545: a scheduled time left over
        // from the failed run would have the replayed message rescheduled instead of run
        envelope.Status = EnvelopeStatus.Incoming;
        envelope.OwnerId = TransportConstants.AnyNode;
        envelope.Attempts = 0;
        envelope.ScheduledTime = null;

        return new IncomingMessage(envelope, _messageStore);
    }

    /// <summary>
    /// GH-6545. Deletes the subscriptions Wolverine versions before 7.2 created, unnamed, on every host start:
    /// those whose query is Wolverine's replay query, whose name is not the reserved one, and that have no
    /// connected client. Returns the names deleted
    /// </summary>
    internal static async Task<IReadOnlyList<string>> RemoveLegacySubscriptionsAsync(IDocumentStore store,
        CancellationToken token)
    {
        var definition = BuildDefinition(store.Conventions);

        var candidates = new List<SubscriptionState>();
        const int pageSize = 100;
        for (var start = 0;; start += pageSize)
        {
            var page = await store.Subscriptions.GetSubscriptionsAsync(start, pageSize, token: token);
            candidates.AddRange(page.Where(x =>
                x.SubscriptionName != SubscriptionName && SameQuery(x.Query, definition.Query)));
            if (page.Count < pageSize) break;
        }

        var removed = new List<string>();
        foreach (var subscription in candidates)
        {
            if (await hasConnectedClientAsync(store, subscription.SubscriptionName, token)) continue;

            try
            {
                await store.Subscriptions.DeleteAsync(subscription.SubscriptionName, token: token);
                removed.Add(subscription.SubscriptionName);
            }
            catch (SubscriptionDoesNotExistException)
            {
                // Another node cleaned it up first
            }
        }

        return removed;
    }

    private static async Task<bool> hasConnectedClientAsync(IDocumentStore store, string name, CancellationToken token)
    {
        var info = await store.Maintenance.SendAsync(
            new GetOngoingTaskInfoOperation(name, OngoingTaskType.Subscription), token);
        return info is OngoingTaskSubscription { TaskConnectionStatus: OngoingTaskConnectionStatus.Active };
    }
}
