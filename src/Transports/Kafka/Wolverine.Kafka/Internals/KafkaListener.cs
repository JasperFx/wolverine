using System.Runtime.ExceptionServices;
using Dekaf;
using Dekaf.Consumer;
using Dekaf.Diagnostics;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.Kafka.Internals;

/// <summary>
/// The Wolverine listener over a Dekaf consumer. Handles both a single-topic endpoint
/// (<see cref="KafkaTopic"/>) and a multi-topic group (<see cref="KafkaTopicGroup"/>) — the
/// subscription is just one consumer over one or more topic names.
///
/// <para>
/// GH-5926. A buffered receiver completes each record once it finishes, not when it queues it
/// (<see cref="ISettlesAfterHandlingListener"/>), so the committed offset never passes a record that is still queued
/// or running. A node that stops with such a record leaves it to the next consumer in the group. For the same reason
/// back pressure pauses a buffered listener's partitions rather than closing its consumer
/// (<see cref="IPausesForBackPressure"/>), so the records it is still working through stay with it.
/// </para>
///
/// <para>
/// GH-5934. A graceful stop is in two phases. <see cref="StopAsync"/> stops fetching: every assigned partition is
/// paused and nothing more goes to the receiver, but the consumer stays in the group and the consume loop keeps
/// committing what finishes. That lets the receiver's drain, which <c>ListeningAgent</c> runs between the stop and
/// the dispose, commit the records its in-flight handlers finish. <see cref="DisposeAsync"/> then flushes and closes
/// the consumer. A record still unfinished at that point is never committed, so the group redelivers it.
/// </para>
/// </summary>
public class KafkaListener : IListener, ISupportDeadLetterQueue, IReportReceiveLoopHealth,
    IReportConnectionState, IKafkaClientHealthSource, ISettlesAfterHandlingListener, IPausesForBackPressure
{
    // How long a single poll waits for a record before the consume loop just loops again. Short enough
    // to keep the receive loop's heartbeat fresh and observe cancellation promptly.
    private static readonly TimeSpan _pollTimeout = TimeSpan.FromSeconds(1);

    // Budget for one consumer-initialization attempt. The consumer is built unconnected so hosts can
    // start while the broker is down; each failed attempt degrades the connection state and the
    // receive loop backs off and retries.
    private static readonly TimeSpan _initializeTimeout = TimeSpan.FromSeconds(10);
    private volatile bool _initialized;
    private volatile bool _initializeFailed;

    private readonly KafkaTopic _endpoint;
    private readonly IKafkaConsumer<string, byte[]> _consumer;

    // Ends the consume loop. Cancelled by the teardown in DisposeAsync (or by StopAsync when it can't stop fetching)
    private readonly CancellationTokenSource _cancellation = new();

    // GH-5934. Cancelled by StopAsync: the loop stops fetching, but keeps the consumer open and keeps committing
    private readonly CancellationTokenSource _stopFetching = new();

    // Interrupts a waiting poll for either of the two above, so StopAsync doesn't wait out a poll timeout
    private readonly CancellationTokenSource _pollCancellation;

    // Set by the consume loop once it has stopped fetching, so StopAsync knows nothing more goes to the receiver
    private readonly TaskCompletionSource _fetchingStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Set once the loop has been stopped and the consumer flushed and closed
    private readonly SemaphoreSlim _teardownLock = new(1, 1);
    private volatile bool _tornDown;

    // Set when the consume loop didn't answer a stop within the drain budget, typically because an inline handler is
    // still running on it. The teardown doesn't wait on it a second time, and the dispose doesn't wait on it at all
    private volatile bool _loopUnresponsive;

    // Captured once: DeferAsync() can run after _stopFetching is disposed, and a token taken from a disposed
    // source throws. The captured token still reports the cancellation that always precedes the dispose.
    private readonly CancellationToken _stopping;
    // GH-3236: the consume loop runs on the shared BackgroundReceiveLoop (backoff on consume errors,
    // plus a heartbeat + fault detection). Offset flush + consumer close still happen in
    // StopAsync/Dispose AFTER the loop has fully exited, so consumer access stays single-threaded (GH-3150).
    private readonly BackgroundReceiveLoop _loop;
    private readonly IReceiver _receiver;
    private readonly string? _messageTypeName;
    private readonly ILogger _logger;
    private readonly KafkaOffsetCommitter _committer;
    // GH-3434: bounded drain budget for shutdown so StopAsync/Dispose can never block forever waiting on
    // a consume loop that hasn't observed cancellation. Sourced from DurabilitySettings.DrainTimeout
    // (default 30s), matching the SQS and RDBMS listeners.
    private readonly TimeSpan _drainTimeout;
    // Broker-per-tenant (GH-3303): the cluster this listener's DLQ records are produced to. Null for the shared
    // (default-cluster) listener, which falls back to the topic's parent transport.
    private readonly KafkaTransport? _tenantTransport;
    // GH-4422: set when the flush and close blew through the drain budget and were abandoned. The close may
    // still be running, so the consumer must not be disposed underneath it.
    private volatile bool _teardownAbandoned;
    // Gives a record without an id of its own the id of its position in the log, so the durable inbox sees a
    // redelivery of it as the duplicate it is. Null for an endpoint without an inbox to deduplicate against.
    private readonly KafkaRecordIdentity? _recordIdentity;

    // Retry-tier topics gate on per-record produce timestamps, and batching only helps inbox-backed endpoints, so
    // everything else hands the receiver one record at a time
    private readonly bool _receivesBatches;

    // Retry-tier partitions paused until their head record is due. Only the consume loop touches it
    private readonly Dictionary<TopicPartition, DateTime> _pausedUntil = new();

    // GH-5926. Set by back pressure, applied by the consume loop, which is the only thing that touches the consumer
    private volatile bool _backPressurePaused;

    // The partitions the consume loop paused for back pressure. Only the consume loop touches it
    private readonly HashSet<TopicPartition> _pausedForBackPressure = new();

    // GH-6128. How many consume attempts in a row failed because the consumer has ended for good, and whether this
    // listener has already asked its listening agent for a rebuild. Only the consume loop touches the counter
    private int _endedConsumerFailures;
    private int _rebuildRequested;
    private bool _consumerProvedHealthy;

    // GH-6227. When the consume loop's polls started succeeding with no record, so a quiet consumer can still prove
    // healthy once it has gone a while without the error. Zero while it has not. Only the consume loop touches it
    private long _quietSince;

    // GH-6227. Set when this listener is one cluster's listener inside a broker-per-tenant compound: a rebuild then
    // replaces just this listener there, rather than restarting the endpoint's listening agent and with it every
    // cluster's consumer
    private CompoundListener? _compound;
    private Func<KafkaListener>? _rebuild;

    /// <summary>
    /// GH-6128. Consecutive "consumer has ended" failures before the listener is rebuilt. More than one, so a single
    /// misclassified error never costs a rebuild.
    /// </summary>
    internal const int EndedConsumerFailuresBeforeRebuild = 3;

    /// <summary>
    /// GH-6227. How long a consumer that delivers no record has to poll without the error before it counts as
    /// healthy, and its cluster's next rebuild starts from the shortest delay again: the longest rebuild delay
    /// </summary>
    internal static readonly TimeSpan QuietPeriodThatProvesAConsumerHealthy = KafkaTopic.MaximumConsumerRebuildDelay;

    /// <summary>
    /// GH-6227. Whether this listener has asked to be rebuilt
    /// </summary>
    internal bool RebuildRequested => Volatile.Read(ref _rebuildRequested) == 1;

    /// <summary>
    /// GH-6227. The pending rebuild's delay and replacement, once one is requested. Exposed for tests
    /// </summary>
    internal Task? PendingRebuild { get; private set; }

    /// <summary>
    /// GH-6227. Makes this the listener of one cluster inside a broker-per-tenant <paramref name="compound" />: a
    /// rebuild replaces it there with the listener <paramref name="rebuild" /> builds
    /// </summary>
    internal void RebuildsWithin(CompoundListener compound, Func<KafkaListener> rebuild)
    {
        _compound = compound;
        _rebuild = rebuild;
    }

    public KafkaListener(KafkaTopic topic, KafkaConsumerOptions config,
        IKafkaConsumer<string, byte[]> consumer, string[] topicNames, IReceiver receiver,
        ILogger<KafkaListener> logger, TimeSpan drainTimeout, KafkaTransport? tenantTransport = null)
        : this(topic, config, consumer, topicNames, receiver, logger, drainTimeout, tenantTransport, null)
    {
    }

    // rebalance is the relay the consumer was built with, so revocations reach this listener's committer
    internal KafkaListener(KafkaTopic topic, KafkaConsumerOptions config,
        IKafkaConsumer<string, byte[]> consumer, string[] topicNames, IReceiver receiver,
        ILogger<KafkaListener> logger, TimeSpan drainTimeout, KafkaTransport? tenantTransport,
        KafkaRebalanceRelay? rebalance)
    {
        _endpoint = topic;
        _logger = logger;
        _drainTimeout = drainTimeout;
        _tenantTransport = tenantTransport;
        Address = topic.Uri;
        _consumer = consumer;

        _messageTypeName = topic.MessageType?.ToMessageTypeName();

        // Only the durable inbox deduplicates on the envelope id. Anywhere else a derived id would be a hash per
        // record on the hot path that buys nothing.
        _recordIdentity = topic.Mode == EndpointMode.Durable
            ? KafkaRecordIdentity.For(topic.Parent, tenantTransport, config)
            : null;

        _receivesBatches = topic.Mode == EndpointMode.Durable && topic.MaximumMessagesToReceive > 1 &&
                           topic.RetryTierDelay == null;

        Config = config;
        _receiver = receiver;
        _stopping = _stopFetching.Token;
        _pollCancellation = CancellationTokenSource.CreateLinkedTokenSource(_cancellation.Token, _stopFetching.Token);
        // GH-6228. A revocation waits for the records still running on the partitions it takes away, bounded by the
        // drain timeout and by KafkaOffsetCommitter.MaximumRevocationWait
        // GH-3478/GH-3303: stored offsets are keyed by broker, tenant and group, so a tenant cluster
        // never overwrites the default cluster's positions (or another tenant's)
        KafkaOffsetStoreKey? offsetStoreKey = null;
        if (topic.CommitMode == CommitMode.Database)
        {
            string? tenantId = null;
            if (tenantTransport != null)
            {
                var tenant = topic.Parent.Tenants.FirstOrDefault(x => ReferenceEquals(x.Transport, tenantTransport));
                tenantId = tenant?.TenantId ?? throw new InvalidOperationException(
                    $"The Kafka transport '{topic.Parent.Protocol}' has no tenant whose cluster is the one " +
                    "this listener consumes");
            }

            offsetStoreKey = new KafkaOffsetStoreKey(topic.Parent.Protocol, tenantId, config.GroupId ?? "");
        }

        _committer = new KafkaOffsetCommitter(consumer, config, topic.CommitMode, topic.CommitBatchCount,
            topic.CommitBatchInterval, logger, drainTimeout, topic.OffsetStore, offsetStoreKey);
        if (rebalance != null)
        {
            rebalance.Committer = _committer;
        }

        _consumer.Subscribe(topicNames);
        _loop = new BackgroundReceiveLoop(Address, logger, consumeOnceAsync, _cancellation.Token);
        _loop.Start();

        // Registered with the transport of the cluster it consumes, for the health check
        ClusterTransport.TrackClient(this);
    }

    // The cluster this listener consumes: a tenant's own under broker-per-tenant (GH-3303), else its topic's transport
    internal KafkaTransport ClusterTransport => _tenantTransport ?? _endpoint.Parent;

    // One consume-and-dispatch pass. ConsumeOneAsync waits up to the poll timeout for a record; a null result means
    // a quiet topic, so just loop. An OperationCanceledException from shutdown ends the loop; any other consume
    // error flows to BackgroundReceiveLoop's log, backoff and retry.
    //
    // Every record goes through tryBuild: tracked so no commit passes it, then mapped. A record that can't be mapped
    // is a poison pill and is completed so its partition moves on.
    //
    // GH-3490: durable endpoints additionally drain whatever records the consumer has already fetched (up to
    // MaximumMessagesToReceive) and hand them to the receiver as one array, so the durable inbox persists them with
    // a single batched insert instead of gating the consume loop on one INSERT round trip per record.
    private async Task<bool> consumeOnceAsync(CancellationToken token)
    {
        if (!_initialized)
        {
            try
            {
                using var initTimeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                initTimeout.CancelAfter(_initializeTimeout);
                await _consumer.InitializeAsync(initTimeout.Token);
                _initialized = true;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                // shutting down, let the loop stop
                throw;
            }
            catch (Exception)
            {
                // Broker unreachable (or slow): report it and let the receive loop back off and retry, so the
                // host stays up
                _initializeFailed = true;
                throw;
            }
        }

        // Commits what handlers finished since the last pass, here on the loop that owns the consumer. This keeps
        // running while back pressure has the partitions paused, so the backlog's offsets are still committed
        await _committer.CommitCompletedAsync();

        if (_stopping.IsCancellationRequested)
        {
            return await pollWithoutFetchingAsync(token);
        }

        if (_backPressurePaused)
        {
            pauseForBackPressure();
        }
        else
        {
            resumeAfterBackPressure();
            resumeDuePartitions();
        }

        ConsumeResult<string, byte[]>? maybe;
        try
        {
            maybe = await _consumer.ConsumeOneAsync(pollTimeout(), _pollCancellation.Token);
        }
        catch (OperationCanceledException) when (_stopping.IsCancellationRequested && !token.IsCancellationRequested)
        {
            // StopAsync interrupted the poll. The next pass stops fetching
            return true;
        }
        catch (Exception e) when (IsConsumerEnded(e))
        {
            // GH-6128. Dekaf ends a consumer's fetching for good on these, and every later ConsumeOneAsync throws
            // again, so the receive loop's retry alone never recovers. Rethrown so the loop still logs and backs off
            _quietSince = 0;
            if (++_endedConsumerFailures >= EndedConsumerFailuresBeforeRebuild)
            {
                requestRebuild(e);
            }

            throw;
        }

        _endedConsumerFailures = 0;
        if (!_consumerProvedHealthy)
        {
            noteSuccessfulPoll(maybe != null);
        }

        if (maybe == null)
        {
            // Poll timeout on a quiet topic; nothing to do this iteration
            return true;
        }

        if (_stopping.IsCancellationRequested)
        {
            // Fetched as StopAsync came in. It was never tracked, so it is never committed: the next consumer gets it
            return true;
        }

        var record = maybe.Value;
        if (_endpoint.RetryTierDelay is { } retryDelay && deferUntilDue(record, retryDelay))
        {
            return true;
        }

        if (!_receivesBatches)
        {
            if (tryBuild(record) is { } envelope)
            {
                await dispatchAsync(envelope, token);
            }

            return true;
        }

        var envelopes = new List<Envelope>(Math.Min(_endpoint.MaximumMessagesToReceive, 32));
        Exception? consumeFailure = null;
        while (true)
        {
            if (tryBuild(record) is { } envelope)
            {
                envelopes.Add(envelope);
                if (envelopes.Count >= _endpoint.MaximumMessagesToReceive) break;
            }

            // Zero-timeout poll: only drains records the consumer already holds locally, never waits on the broker,
            // so a quiet topic still processes each record immediately
            ConsumeResult<string, byte[]>? next;
            try
            {
                next = await _consumer.ConsumeOneAsync(TimeSpan.Zero, CancellationToken.None);
            }
            catch (Exception e)
            {
                // The records already taken are tracked, so they are dispatched before the failure reaches the loop
                consumeFailure = e;
                break;
            }

            if (next == null) break;
            record = next.Value;
        }

        await dispatchAsync(envelopes, token);

        if (consumeFailure != null)
        {
            ExceptionDispatchInfo.Throw(consumeFailure);
        }

        return true;
    }

    /// <summary>
    /// GH-6227. The fetch errors Dekaf (1.32 on) delivers for one partition and then goes on: the consumer and its
    /// other partitions keep fetching, and the partition is fetched again after its backoff, so the error recurs until
    /// something outside the consumer changes (an ACL, the committed offset). A new consumer fixes none of them
    /// </summary>
    private static readonly HashSet<Dekaf.Protocol.ErrorCode> _partitionFetchErrors =
    [
        Dekaf.Protocol.ErrorCode.TopicAuthorizationFailed,
        Dekaf.Protocol.ErrorCode.ClusterAuthorizationFailed,
        Dekaf.Protocol.ErrorCode.UnsupportedCompressionType,
        Dekaf.Protocol.ErrorCode.UnsupportedVersion,
        Dekaf.Protocol.ErrorCode.OffsetOutOfRange
    ];

    /// <summary>
    /// GH-6128. Whether a consume failure means this consumer has stopped fetching for good: an authentication
    /// failure, or another non-retriable error of the consumer itself, such as one of its group. Dekaf wraps fetch
    /// errors in a <see cref="Dekaf.Errors.ConsumeException"/>, so the wrapper is looked through and the error it
    /// carries decides.
    ///
    /// <para>GH-6227. The fetch errors that concern one partition (<see cref="_partitionFetchErrors" />, and a
    /// truncated log under AutoOffsetReset.None) do not end a Dekaf consumer since 1.32, and a new consumer cannot
    /// fix them, so they no longer count. On a quiet listener three in a row used to rebuild it to no effect, and on
    /// a busy one the other partitions' records meant they never did.</para>
    /// </summary>
    internal static bool IsConsumerEnded(Exception exception)
    {
        for (var e = exception; e != null; e = e.InnerException)
        {
            switch (e)
            {
                case Dekaf.Errors.AuthenticationException:
                    return true;
                case Dekaf.Errors.LogTruncationException:
                    return false;
                case Dekaf.Errors.ConsumeException:
                    continue;
                case Dekaf.Errors.KafkaException kafka when kafka.ErrorCode is { } code &&
                                                            _partitionFetchErrors.Contains(code):
                    return false;
                case Dekaf.Errors.AuthorizationException:
                    return true;
                case Dekaf.Errors.KafkaException kafka:
                    return !kafka.IsRetriable;
            }
        }

        return false;
    }

    // GH-6227. Under broker-per-tenant, the cluster this listener consumes, for the log
    private string clusterDescription => _tenantTransport == null ? "the default cluster" : "a tenant's cluster";

    // GH-6128. A new consumer is the only thing that reads the partitions again, so rebuild this listener -- which
    // builds a new one with a new consumer -- once the cause may have cleared. Off the receive loop: the rebuild stops
    // this listener and waits for that very loop to finish.
    //
    // GH-6227. A listener inside a broker-per-tenant compound replaces just itself there; any other asks the listening
    // agent to restart. The back-off is counted per cluster. The delay ends as soon as this listener stops or the
    // runtime starts shutting down, and nothing is rebuilt after either. The cluster reports Degraded health until then
    private void requestRebuild(Exception cause)
    {
        if (Interlocked.Exchange(ref _rebuildRequested, 1) == 1) return;

        IListeningAgent? agent = null;
        if (_compound == null)
        {
            agent = _endpoint.Runtime?.Endpoints.FindListeningAgent(Address);
            if (agent == null)
            {
                _logger.LogError(cause,
                    "The Kafka consumer for {Uri} has stopped fetching for good and no listening agent was found to rebuild it",
                    Address);
                return;
            }
        }

        var cluster = ClusterTransport;
        var delay = _endpoint.NextConsumerRebuildDelay(cluster);
        _logger.LogError(cause,
            "The Kafka consumer for {Uri} on {Cluster} has stopped fetching for good; rebuilding the listener with a new consumer in {Delay}",
            Address, clusterDescription, delay);

        // Created here, on the consume loop, while every token behind it is still live. StopAsync and the teardown
        // both cancel _pollCancellation
        var runtimeStopping = (_endpoint.Runtime as WolverineRuntime)?.Stopping ?? CancellationToken.None;
        var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_pollCancellation.Token, runtimeStopping);

        cluster.ListenerAwaitsRebuild(this);
        PendingRebuild = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(delay, cancellation.Token);

                if (_compound != null)
                {
                    await rebuildWithinCompoundAsync(cancellation.Token);
                }
                else
                {
                    await agent!.RestartAsync();
                }
            }
            catch (OperationCanceledException)
            {
                // This listener was stopped, or the runtime is shutting down, so whoever did that decides what
                // happens next
            }
            catch (Exception e)
            {
                _logger.LogError(e, "Could not rebuild the Kafka listener for {Uri} on {Cluster}", Address,
                    clusterDescription);
            }
            finally
            {
                cluster.ListenerRebuilt(this);
                cancellation.Dispose();
            }
        }, CancellationToken.None);
    }

    // GH-6227. Swaps this listener for a new one with a new consumer, inside its broker-per-tenant compound, then
    // stops and disposes this one. The other clusters' listeners are not touched
    private async Task rebuildWithinCompoundAsync(CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();

        var replacement = _rebuild!();
        if (!_compound!.TryReplace(this, replacement))
        {
            // The compound is stopping, so the listening agent is taking every cluster's listener down
            await replacement.StopAsync();
            await replacement.DisposeAsync();
            return;
        }

        _logger.LogInformation("Rebuilt the Kafka listener for {Uri} on {Cluster} with a new consumer", Address,
            clusterDescription);

        await StopAsync();
        await DisposeAsync();
    }

    // GH-6227. A successful poll. A delivered record proves the consumer healthy at once; polls with no record only
    // once they have gone on without the error for a while, so a quiet poll right after a rebuild proves nothing
    private void noteSuccessfulPoll(bool delivered)
    {
        if (!delivered)
        {
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_quietSince == 0)
            {
                _quietSince = now;
                return;
            }

            if (System.Diagnostics.Stopwatch.GetElapsedTime(_quietSince, now) < QuietPeriodThatProvesAConsumerHealthy)
            {
                return;
            }
        }

        // This consumer works, so the next rebuild of its cluster's listener starts from the shortest delay again
        _consumerProvedHealthy = true;
        _endpoint.ConsumerProvedHealthy(ClusterTransport);
    }

    // Tracks the record so no commit passes it, then maps it. Null for a poison pill, which is completed instead.
    private Envelope? tryBuild(ConsumeResult<string, byte[]> record)
    {
        _committer.Track(record.Topic, record.Partition, record.Offset);

        try
        {
            return buildEnvelope(record);
        }
        catch (Exception e)
        {
            _committer.Complete(record.Topic, record.Partition, record.Offset);
            _logger.LogError(e, "Error trying to map Kafka message to a Wolverine envelope");
            return null;
        }
    }

    private async Task dispatchAsync(Envelope envelope, CancellationToken token)
    {
        try
        {
            await _receiver.ReceivedAsync(this, envelope);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            completeUndelivered(envelope);
            _logger.LogError(e, "The receiver for {Uri} rejected envelope {EnvelopeId}, so its record is skipped",
                Address, envelope.Id);
        }
    }

    private async Task dispatchAsync(List<Envelope> envelopes, CancellationToken token)
    {
        switch (envelopes.Count)
        {
            case 0:
                return;
            case 1:
                await dispatchAsync(envelopes[0], token);
                return;
        }

        try
        {
            await _receiver.ReceivedAsync(this, envelopes.ToArray());
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            foreach (var envelope in envelopes) completeUndelivered(envelope);
            _logger.LogError(e, "The receiver for {Uri} rejected a batch of {Count} envelopes, so their records are skipped",
                Address, envelopes.Count);
        }
    }

    // A record the receiver never took is completed like a poison pill, so its partition is not held at it forever
    private void completeUndelivered(Envelope envelope)
    {
        _committer.Complete(envelope.TopicName!, envelope.PartitionId!.Value, envelope.Offset);
    }

    // Non-blocking retry-tier topic (GH-3148): a record is due its fixed delay after it was produced. Records in a
    // tier are time-ordered, so one that is not due yet holds back its own partition only: the partition is paused and
    // rewound to the record, which is delivered again once resumeDuePartitions lets the partition go.
    private bool deferUntilDue(ConsumeResult<string, byte[]> record, TimeSpan retryDelay)
    {
        var due = record.Timestamp.UtcDateTime + retryDelay;
        // wall clock: the record's timestamp was stamped by the Kafka client or broker on its own real clock
        if (due <= DateTime.UtcNow)
        {
            return false;
        }

        var partition = new TopicPartition(record.Topic, record.Partition);
        _consumer.Partitions.Pause(partition);
        _consumer.Positions.Seek(new TopicPartitionOffset(record.Topic, record.Partition, record.Offset));
        _pausedUntil[partition] = due;
        return true;
    }

    // GH-5934. After StopAsync, and until DisposeAsync ends the loop: every assigned partition stays paused, so the
    // consumer stays in the group without fetching, and each pass still commits what the draining receiver finished.
    // A record a poll hands back anyway is dropped without being tracked, so it is never committed.
    private async Task<bool> pollWithoutFetchingAsync(CancellationToken token)
    {
        pauseForBackPressure();
        _fetchingStopped.TrySetResult();

        await _consumer.ConsumeOneAsync(_pollTimeout, token);
        return true;
    }

    // GH-5926. Pauses every assigned partition, including any a rebalance assigned since the last pass. The consumer
    // keeps polling, which keeps it in the group, and holds the paused partitions' records for after the resume
    private void pauseForBackPressure()
    {
        var assignment = _consumer.Assignment.ToArray();

        // A partition a rebalance took away loses its pause with it, so pause it again if it ever comes back
        _pausedForBackPressure.IntersectWith(assignment);

        List<TopicPartition>? toPause = null;
        foreach (var partition in assignment)
        {
            if (_pausedForBackPressure.Add(partition)) (toPause ??= []).Add(partition);
        }

        if (toPause != null)
        {
            _consumer.Partitions.Pause(toPause.ToArray());
        }
    }

    // Resumes what back pressure paused, except retry-tier partitions still waiting on their head record, and
    // partitions this consumer no longer owns
    private void resumeAfterBackPressure()
    {
        if (_pausedForBackPressure.Count == 0) return;

        var assigned = _consumer.Assignment.ToHashSet();
        var toResume = _pausedForBackPressure
            .Where(x => assigned.Contains(x) && !_pausedUntil.ContainsKey(x))
            .ToArray();
        _pausedForBackPressure.Clear();

        if (toResume.Length > 0)
        {
            _consumer.Partitions.Resume(toResume);
        }
    }

    private void resumeDuePartitions()
    {
        if (_pausedUntil.Count == 0) return;

        // wall clock: each pause ends at a Kafka record timestamp plus the tier's delay, see deferUntilDue
        var now = DateTime.UtcNow;
        List<TopicPartition>? due = null;
        foreach (var (partition, until) in _pausedUntil)
        {
            if (until <= now) (due ??= []).Add(partition);
        }

        if (due == null) return;

        foreach (var partition in due) _pausedUntil.Remove(partition);
        _consumer.Partitions.Resume(due.ToArray());
    }

    // Wakes the loop when the next paused retry-tier partition is due rather than up to a poll timeout later
    private TimeSpan pollTimeout()
    {
        if (_pausedUntil.Count == 0) return _pollTimeout;

        // wall clock: the poll wakes in real time when a pause, set from a Kafka record timestamp, ends
        var next = _pausedUntil.Values.Min() - DateTime.UtcNow;
        return next <= TimeSpan.Zero ? TimeSpan.Zero : next < _pollTimeout ? next : _pollTimeout;
    }

    private Envelope buildEnvelope(ConsumeResult<string, byte[]> result)
    {
        return BuildEnvelope(_endpoint, _endpoint.EnvelopeMapper!, result, _recordIdentity, _messageTypeName, Config.GroupId);
    }

    /// <summary>
    /// The envelope a listener on <paramref name="endpoint" /> builds for a consumed record. GH-6688: shared with
    /// <see cref="KafkaTopic" />'s raw message reading, so a contract test reads a record exactly as the listener does
    /// </summary>
    internal static Envelope BuildEnvelope(KafkaTopic endpoint, IKafkaEnvelopeMapper mapper,
        ConsumeResult<string, byte[]> result, KafkaRecordIdentity? identity, string? messageTypeName, string? groupId)
    {
        var envelope = mapper.CreateEnvelope(result, identity);
        envelope.TopicName = result.Topic;
        envelope.Offset = result.Offset;
        envelope.PartitionId = result.Partition;
        envelope.MessageType ??= messageTypeName;

        if (endpoint.GroupByMessageKey)
        {
            // GH-3140: shard by-key processing on the Kafka message key.
            envelope.GroupId = result.Key;
        }
        else if (endpoint.StampConsumerGroupIdOnEnvelope)
        {
            envelope.GroupId = groupId;
        }

        return envelope;
    }

    public KafkaConsumerOptions Config { get; }

    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    // GH-3236: surface the consume loop's liveness (heartbeat + faulted/hung detection) for EndpointHealthSnapshot.
    public ReceiveLoopStatus ReceiveLoopStatus => _loop.ReceiveLoopStatus;
    public DateTimeOffset? LastReceiveLoopActivityAt => _loop.LastReceiveLoopActivityAt;

    // GH-3454: the consumer's own broker connection status. Before it first connects there is none, so a failed
    // initialization reports Disconnected.
    public TransportConnectionState ConnectionState
    {
        get
        {
            if (!_initialized)
            {
                return _initializeFailed ? TransportConnectionState.Disconnected : TransportConnectionState.Unknown;
            }

            var status = ((IKafkaClientHealthSource)this).Status;
            return status == null ? TransportConnectionState.Unknown : KafkaConnectionState.From(status);
        }
    }

    KafkaClientStatus? IKafkaClientHealthSource.Status =>
        _initialized ? (_consumer as IKafkaClientStatusProvider)?.GetStatus() : null;

    bool IKafkaClientHealthSource.FailedToConnect => !_initialized && _initializeFailed;

    /// <summary>
    /// Records waiting on the broker across this consumer's assigned partitions, as of its latest fetches. Null
    /// until the lag of at least one partition is known.
    /// </summary>
    internal long? CurrentLag()
    {
        if (!_initialized || _consumer is not IConsumerLag lag)
        {
            return null;
        }

        long? total = null;
        foreach (var partition in _consumer.Assignment)
        {
            if (lag.GetCurrentLag(partition) is { } partitionLag)
            {
                total = (total ?? 0) + partitionLag;
            }
        }

        return total;
    }

    public ValueTask CompleteAsync(Envelope envelope)
    {
        if (envelope.TopicName != null && envelope.PartitionId.HasValue)
        {
            _committer.Complete(envelope.TopicName, envelope.PartitionId.Value, envelope.Offset);
        }

        return ValueTask.CompletedTask;
    }

    // GH-5926. Only a buffered listener: it settles each record once it finishes, so closing its consumer would hand
    // the backlog back to the group. A durable listener's records are already in the inbox, so it stops as before
    bool IPausesForBackPressure.PausesForBackPressure => _endpoint.Mode == EndpointMode.BufferedInMemory;

    ValueTask IPausesForBackPressure.PauseForBackPressureAsync()
    {
        _backPressurePaused = true;
        return ValueTask.CompletedTask;
    }

    ValueTask IPausesForBackPressure.ResumeAfterBackPressureAsync()
    {
        _backPressurePaused = false;
        return ValueTask.CompletedTask;
    }

    /// <summary>
    /// GH-5926. Whether back pressure has this listener paused
    /// </summary>
    internal bool IsPausedForBackPressure => _backPressurePaused;

    internal KafkaOffsetCommitter Committer => _committer;

    public ValueTask DeferAsync(Envelope envelope)
    {
        // Really just a retry, but never inline: see KafkaDeferredRedelivery (GH-5236)
        return KafkaDeferredRedelivery.DeferAsync(this, _receiver, envelope, _stopping, _logger);
    }

    public async ValueTask DisposeAsync()
    {
        ClusterTransport.ForgetClient(this);
        await teardownAsync();

        if (_loopUnresponsive)
        {
            // The loop is still stuck past every drain budget. Waiting on it would hang shutdown (GH-3434), so leave it
            _logger.LogDebug("Not waiting on the consume loop for {Uri} because it did not stop within the drain timeout",
                Address);
            return;
        }

        await _loop.DisposeAsync();
        _pollCancellation.Dispose();
        _stopFetching.Dispose();
        _cancellation.Dispose();

        if (_teardownAbandoned)
        {
            _logger.LogDebug(
                "Not disposing the Kafka consumer for {Uri} because its close was abandoned and may still be running",
                Address);
            return;
        }

        try
        {
            await _consumer.DisposeAsync();
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Error disposing Kafka consumer");
        }
    }

    public Uri Address { get; }

    /// <summary>
    /// The topic endpoint this listener consumes. Its <see cref="KafkaTopic.Parent"/> is the (possibly named)
    /// broker the listener belongs to. GH-6064.
    /// </summary>
    internal KafkaTopic Topic => _endpoint;

    // #5980. A scheduled retry this listener cannot schedule natively goes to the durable inbox, and the original
    // delivery is then acknowledged, or the broker redelivers it and the handler runs twice
    public bool RequiresAckAfterPersistedRetry => true;

    /// <summary>
    /// GH-5934. Stops fetching, but leaves the consumer open and in the group so that records finished while the
    /// receiver drains are still committed. <see cref="DisposeAsync"/> flushes and closes the consumer. Once this
    /// returns, nothing more is handed to the receiver.
    /// </summary>
    public async ValueTask StopAsync()
    {
        if (_tornDown || _stopFetching.IsCancellationRequested) return;

        await _stopFetching.CancelAsync();

        // A consumer that never initialized has nothing to commit, and a loop that is no longer running can't stop
        // fetching for us, so there is nothing to keep open
        if (_initialized && _loop.ReceiveLoopStatus == ReceiveLoopStatus.Running)
        {
            try
            {
                // Bounded like the rest of the stop (GH-3434): the loop may be waiting on the receiver to take a record
                await _fetchingStopped.Task.WaitAsync(_drainTimeout);
                return;
            }
            catch (TimeoutException)
            {
                _loopUnresponsive = true;
                _logger.LogWarning(
                    "{Uri}: the Kafka consume loop did not stop fetching within the drain timeout of {DrainTimeout}, so the consumer is being closed now",
                    Address, _drainTimeout);
            }
        }

        await teardownAsync();
    }

    // Ends the consume loop, then flushes and closes the consumer, once
    private async Task teardownAsync()
    {
        await _teardownLock.WaitAsync();
        try
        {
            if (_tornDown) return;
            _tornDown = true;
            await stopLoopFlushAndCloseAsync();
        }
        finally
        {
            _teardownLock.Release();
        }
    }

    private async Task stopLoopFlushAndCloseAsync()
    {
        // GH-6228. The receiver has drained by now, so the close's revocation, or one already waiting, waits no longer
        // for a record still running: the group redelivers it
        _committer.StopWaitingOnRevocations();

        await _stopFetching.CancelAsync();
        await _cancellation.CancelAsync();
        // Drain the loop within a bounded budget so shutdown can never hang (GH-3434). On a clean drain the
        // consume loop has exited and consumer access is single-threaded before we flush + close (GH-3150).
        // A loop that already ignored StopAsync for a whole drain budget isn't waited on again
        await _loop.StopAsync(_loopUnresponsive ? TimeSpan.Zero : _drainTimeout);
        if (_loop.ReceiveLoopStatus is ReceiveLoopStatus.Running)
        {
            _loopUnresponsive = true;
        }

        // A consumer that never initialized (broker down since startup) has nothing to flush or close
        if (!_initialized)
        {
            return;
        }

        // GH-4422: the flush and close are bounded by the same drain budget, so an unreachable coordinator
        // cannot hold shutdown past DrainTimeout. Anything left uncommitted is redelivered after the rebalance.
        try
        {
            await flushAndCloseAsync().WaitAsync(_drainTimeout);
        }
        catch (TimeoutException)
        {
            _teardownAbandoned = true;
            _logger.LogWarning(
                "{Uri}: the Kafka consumer did not flush offsets and close within the drain timeout of {DrainTimeout}. Abandoning the wait so shutdown can finish; uncommitted offsets will be redelivered.",
                Address, _drainTimeout);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Error closing Kafka consumer on shutdown");
        }
    }

    private async Task flushAndCloseAsync()
    {
        await _committer.FlushAsync();
        await _consumer.CloseAsync(CancellationToken.None);
    }

    public bool NativeDeadLetterQueueEnabled => _endpoint.NativeDeadLetterQueueEnabled;

    public async Task MoveToErrorsAsync(Envelope envelope, Exception exception)
    {
        // Broker-per-tenant (GH-3303): a tenant listener must DLQ onto its own cluster, not the shared one.
        var transport = ClusterTransport;
        var dlqTopicName = transport.DeadLetterQueueTopicName;

        try
        {
            // Stamp the standard failure metadata (exception info + original
            // destination/partition/offset) so the mapper carries it as Kafka headers. GH-3474
            DeadLetterQueueConstants.StampFailureMetadata(envelope, exception);
            var record = await _endpoint.EnvelopeMapper!.CreateMessage(envelope);

            // ProduceAsync completes on the broker's ack, so the record is durable once it returns
            var producer = await transport.ProducerFor(_endpoint).GetAsync();
            await producer.ProduceAsync(record.ToProducerMessage(dlqTopicName), CancellationToken.None);

            _logger.LogInformation(
                "Moved envelope {EnvelopeId} to dead letter queue topic {DlqTopic}. Exception: {ExceptionType}: {ExceptionMessage}",
                envelope.Id, dlqTopicName, exception.GetType().Name, exception.Message);

            // Advance past the failed message's specific offset now that it's safely in the DLQ.
            if (envelope.TopicName != null && envelope.PartitionId.HasValue)
            {
                _committer.Complete(envelope.TopicName, envelope.PartitionId.Value, envelope.Offset);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to move envelope {EnvelopeId} to dead letter queue topic {DlqTopic}",
                envelope.Id, dlqTopicName);
            throw;
        }
    }
}
