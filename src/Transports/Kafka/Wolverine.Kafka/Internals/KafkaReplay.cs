using Dekaf;
using Dekaf.Admin;
using Dekaf.Consumer;
using Dekaf.Protocol;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.Kafka.Internals;

/// <summary>
/// Executes a bounded, one-shot Kafka replay (GH-3147): a separate <c>Assign()</c>-based consumer (with
/// either the requested group id or a unique throwaway group id, and no commits or offset stores) seeks to the
/// requested start on each partition, reads forward to the end boundary, and feeds every record through the
/// normal Wolverine handler pipeline. The live consumer group's committed offsets are never touched.
/// </summary>
internal sealed class KafkaReplay
{
    private static readonly TimeSpan _metadataTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _pollTimeout = TimeSpan.FromSeconds(1);

    private readonly KafkaTransport _transport;
    private readonly IWolverineRuntime _runtime;
    private readonly ILogger _logger;

    public KafkaReplay(KafkaTransport transport, IWolverineRuntime runtime)
    {
        _transport = transport;
        _runtime = runtime;
        _logger = runtime.LoggerFactory.CreateLogger<KafkaReplay>();
    }

    public async Task<KafkaReplayResult> ExecuteAsync(KafkaReplayRequest request, CancellationToken token)
    {
        if (request.FromOffset.HasValue && request.FromTimestamp.HasValue)
            throw new ArgumentException("Specify only one of FromOffset or FromTimestamp", nameof(request));
        if (request.ToOffset.HasValue && request.ToTimestamp.HasValue)
            throw new ArgumentException("Specify only one of ToOffset or ToTimestamp", nameof(request));

        // Looked up rather than indexed: the indexer adds an endpoint for any name it is given, and a replay
        // of a topic the application does not configure, or of a misspelt name, must not leave one behind.
        // Compiled before its mapper is built, so a transient topic gets the serializers and other settings
        // the endpoint policies give a topic; a configured one is already compiled.
        var topic = _transport.Topics.TryFind(request.Topic, out var configured)
            ? configured
            : new KafkaTopic(_transport, request.Topic, EndpointRole.Application);
        topic.Compile(_runtime);
        var mapper = topic.EnsureEnvelopeMapper(_runtime);
        var messageTypeName = topic.MessageType?.ToMessageTypeName();
        var pipeline = _runtime.Pipeline;
        var callback = new ReplayChannelCallback();

        // The Destination stamp below has to imitate whichever endpoint actually listens to this topic,
        // which is not always the topic itself.
        var liveEndpoint = LiveListeningEndpointFor(topic, _transport);

        // Assign-only consumer: use the requested group id when configured, otherwise a unique group sharing the
        // live group's prefix. It never commits or stores offsets.
        var config = _transport.ConsumerConfig.Clone();
        config.GroupId = ReplayGroupIdFor(topic, _transport, _runtime.Options.ServiceName, request.GroupId);
        config.GroupInstanceId = null;
        config.OffsetCommitMode = OffsetCommitMode.Manual;
        config.EnableAutoOffsetStore = false;

        await using var consumer = _transport.CreateConsumer(config);
        await consumer.InitializeAsync(token);

        var partitions = await ResolvePartitions(request);
        var plan = await BuildPlan(consumer, request, partitions, token);

        var toAssign = plan.Where(x => x.Start < x.End)
            .Select(x => new TopicPartitionOffset(x.Partition.Topic, x.Partition.Partition, x.Start)).ToList();

        if (toAssign.Count == 0)
        {
            return new KafkaReplayResult { RecordsReplayed = 0, PartitionsReplayed = 0 };
        }

        // Assign at the requested start offsets in one call
        consumer.Partitions.IncrementalAssign(toAssign);

        var ends = plan.Where(x => x.Start < x.End).ToDictionary(x => x.Partition, x => x.End);
        var remaining = new HashSet<TopicPartition>(ends.Keys);
        long replayed = 0;

        _logger.LogInformation("Starting Kafka replay of topic {Topic} across {Count} partition(s)",
            request.Topic, remaining.Count);

        // Disposing the consumer closes it. With no group there is nothing to commit, so the live group's offsets
        // are untouched.
        while (!token.IsCancellationRequested)
        {
            // GH-6131. A partition is done once the consumer's position reaches its end, not when a record at
            // end - 1 arrives: the position also moves past the commit and abort markers of transactions and
            // past aborted records, which are never handed out, so a range that ends with one of them ends too.
            foreach (var finished in remaining.Where(x => consumer.Positions.GetPosition(x) >= ends[x]).ToList())
            {
                remaining.Remove(finished);
                consumer.Partitions.Pause([finished]);
            }

            if (remaining.Count == 0)
            {
                break;
            }

            ConsumeResult<string, byte[]>? maybe;
            try
            {
                maybe = await consumer.ConsumeOneAsync(_pollTimeout, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            if (maybe == null)
            {
                continue;
            }

            var result = maybe.Value;
            var tp = new TopicPartition(result.Topic, result.Partition);
            if (!remaining.Contains(tp))
            {
                continue;
            }

            if (result.Offset >= ends[tp])
            {
                // Past this partition's end boundary, so not replayed. The position check above ends it.
                continue;
            }

            var envelope = mapper.CreateEnvelope(result);
            envelope.TopicName = result.Topic;
            envelope.Offset = result.Offset;
            envelope.PartitionId = result.Partition;
            envelope.MessageType ??= messageTypeName;

            // The live receivers stamp Destination when they accept an envelope, and the pipeline relies
            // on it: the executor logs it after every handler run and dead-lettering keys the inbox row
            // on it. Without it each replayed record threw a NullReferenceException after its handler
            // succeeded, and one whose handler failed could not be dead-lettered.
            //
            // Envelope.MarkReceived stamps the *listener's* Address, which for a topic consumed through
            // ListenToKafkaTopics(...) is the group endpoint's Uri rather than the topic's -- so this has
            // to follow that endpoint, or the dead letter row, the metrics tag and the endpoint the
            // pipeline resolves from Destination all name something the live path never names.
            envelope.Destination ??= liveEndpoint.Uri;

            await pipeline.InvokeAsync(envelope, callback);
            replayed++;
        }

        _logger.LogInformation("Finished Kafka replay of topic {Topic}: {Count} record(s) replayed",
            request.Topic, replayed);

        return new KafkaReplayResult { RecordsReplayed = replayed, PartitionsReplayed = ends.Count };
    }

    /// <summary>
    /// The throwaway replay group is named after the group the topic's live listener consumes under —
    /// see <see cref="LiveListeningEndpointFor" /> for which endpoint that is — else the transport's, else
    /// the service name. Brokers commonly grant consumer groups by prefix (Confluent Cloud ACLs are the
    /// usual case), and the live group is the one prefix the application is known to hold; the service
    /// name alone defaults to the entry assembly name, which such an ACL refuses with "Group
    /// authorization failed". A requested group id overrides this generated id verbatim.
    ///
    /// <para>A hot-tail listener's group is deliberately not borrowed; see <see cref="liveGroupIdOf" />.</para>
    /// </summary>
    internal static string ReplayGroupIdFor(KafkaTopic topic, KafkaTransport transport, string serviceName,
        string? requestedGroupId = null)
    {
        if (!string.IsNullOrWhiteSpace(requestedGroupId))
        {
            return requestedGroupId;
        }

        var liveGroupId = liveGroupIdOf(LiveListeningEndpointFor(topic, transport));

        if (string.IsNullOrEmpty(liveGroupId))
        {
            liveGroupId = transport.ConsumerConfig.GroupId;
        }

        if (string.IsNullOrEmpty(liveGroupId))
        {
            // Unreachable from a started host: KafkaTransport.tryBuildSystemEndpoints does
            // ConsumerConfig.GroupId ??= Options.ServiceName at bootstrap, so the transport branch above has
            // already answered. Kept for a replay resolved before that runs.
            liveGroupId = serviceName;
        }

        return $"{liveGroupId}-replay-{Guid.NewGuid():N}";
    }

    /// <summary>
    /// The endpoint whose live listener would have received this topic's records. Normally the topic
    /// itself, but <c>ListenToKafkaTopics(...)</c> keeps both the consumer config and the listener's
    /// Address on the <see cref="KafkaTopicGroup" /> rather than on the individual topics, so a topic
    /// consumed that way has to imitate the group instead.
    /// </summary>
    internal static KafkaTopic LiveListeningEndpointFor(KafkaTopic topic, KafkaTransport transport)
    {
        // A topic under its own consumer group is its own listener. GetEffectiveConsumerConfig() fills this
        // in from the transport when the listener is built, so after bootstrap it is set for every topic
        // that really does listen -- and null for one that only gets replayed.
        if (topic is KafkaTopicGroup || !string.IsNullOrEmpty(topic.ConsumerConfig?.GroupId))
        {
            return topic;
        }

        return transport.TopicGroups.FirstOrDefault(x => x.TopicNames.Contains(topic.TopicName)) ?? topic;
    }

    private async Task<List<TopicPartition>> ResolvePartitions(KafkaReplayRequest request)
    {
        await using var admin = _transport.CreateAdminClient();
        using var timeout = new CancellationTokenSource(_metadataTimeout);

        // The metadata request would otherwise ask the broker to create a missing topic, and with
        // auto.create.topics.enable (Kafka's default) it does.
        var described = await admin.DescribeTopicsAsync([request.Topic],
            new DescribeTopicsOptions { AllowAutoTopicCreation = false }, timeout.Token);
        var found = described.TryGetValue(request.Topic, out var topicDescription);
        if (!found || topicDescription!.ErrorCode != ErrorCode.None)
        {
            throw new InvalidOperationException(
                $"Unable to read metadata for Kafka topic '{request.Topic}': {(found ? topicDescription!.ErrorCode.ToString() : "not found")}");
        }

        var ids = topicDescription.Partitions.Select(x => x.PartitionIndex);
        if (request.Partitions is { Length: > 0 })
        {
            var wanted = request.Partitions.ToHashSet();
            ids = ids.Where(wanted.Contains);
        }

        return ids.Select(id => new TopicPartition(request.Topic, id)).ToList();
    }

    private static async Task<List<PartitionPlan>> BuildPlan(IKafkaConsumer<string, byte[]> consumer,
        KafkaReplayRequest request, List<TopicPartition> partitions, CancellationToken token)
    {
        var startTimes = request.FromTimestamp.HasValue
            ? await OffsetsForTimes(consumer, partitions, request.FromTimestamp.Value, token)
            : null;
        var endTimes = request.ToTimestamp.HasValue
            ? await OffsetsForTimes(consumer, partitions, request.ToTimestamp.Value, token)
            : null;

        var plan = new List<PartitionPlan>();
        foreach (var tp in partitions)
        {
            var watermarks = await consumer.Offsets.QueryWatermarkOffsetsAsync(tp, token);
            var low = watermarks.Low;
            var high = watermarks.High;

            long start;
            if (request.FromOffset.HasValue)
            {
                start = Math.Clamp(request.FromOffset.Value, low, high);
            }
            else if (startTimes != null)
            {
                var resolved = startTimes.TryGetValue(tp, out var s) ? s : -1;
                start = resolved < 0 ? high : Math.Clamp(resolved, low, high);
            }
            else
            {
                start = low;
            }

            long end;
            if (request.ToOffset.HasValue)
            {
                end = Math.Clamp(request.ToOffset.Value, low, high);
            }
            else if (endTimes != null)
            {
                var resolved = endTimes.TryGetValue(tp, out var e) ? e : -1;
                end = resolved < 0 ? high : Math.Clamp(resolved, low, high);
            }
            else
            {
                end = high;
            }

            plan.Add(new PartitionPlan(tp, start, end));
        }

        return plan;
    }

    private static async Task<IReadOnlyDictionary<TopicPartition, long>> OffsetsForTimes(
        IKafkaConsumer<string, byte[]> consumer, List<TopicPartition> partitions, DateTimeOffset timestamp,
        CancellationToken token)
    {
        var request = partitions
            .Select(tp => new TopicPartitionTimestamp(tp, timestamp))
            .ToList();

        return await consumer.Offsets.GetOffsetsForTimesAsync(request, token);
    }

    private sealed record PartitionPlan(TopicPartition Partition, long Start, long End);

    private sealed class ReplayChannelCallback : IChannelCallback
    {
        public IHandlerPipeline? Pipeline => null;
        public ValueTask CompleteAsync(Envelope envelope) => ValueTask.CompletedTask;
        public ValueTask DeferAsync(Envelope envelope) => ValueTask.CompletedTask;
    }

    /// <summary>
    /// The group id a replay may borrow a prefix from, or null when the endpoint has none worth borrowing.
    /// </summary>
    private static string? liveGroupIdOf(KafkaTopic endpoint)
    {
        // A hot-tail listener joins an ephemeral, per-process {ServiceName}-hot-tail-{guid} group, and
        // ApplyHotTailConfig stamps that onto this very ConsumerConfig when the listener is built. Borrowing
        // it would nest one throwaway group inside another and still leave the replay on the ServiceName
        // prefix this method exists to get off, so fall through to the transport's group instead.
        if (endpoint.IsHotTail)
        {
            return null;
        }

        return endpoint.ConsumerConfig?.GroupId;
    }
}
