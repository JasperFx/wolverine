using System.Diagnostics;
using System.Linq;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports;

namespace Wolverine.Redis.Internal;

public class RedisStreamListener : IListener, ISupportDeadLetterQueue, IReportConnectionState, IReportReceiveLoopHealth,
    ISupportNativeScheduling, IPausesForBackPressure
{
    private readonly RedisTransport _transport;
    private readonly RedisStreamEndpoint _endpoint;
    private readonly IWolverineRuntime _runtime;
    private readonly IReceiver _receiver;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly DurabilitySettings _settings;

    // GH-3236: the main XREADGROUP/XAUTOCLAIM consumer loop now runs on the shared BackgroundReceiveLoop, which
    // owns the task, backoff, idle delay, heartbeat, and teardown. _autoClaimWatch is cross-iteration timing state
    // (when to switch a poll to XAUTOCLAIM), promoted to a field now that the loop body is per-iteration.
    private BackgroundReceiveLoop? _loop;
    private readonly Stopwatch _autoClaimWatch = Stopwatch.StartNew();
    private Task? _scheduledTask;
    private ListeningStatus _status = ListeningStatus.Stopped;
    private string _consumerName;

    // GH-4521. True when the startup XACKDEL capability probe could not reach a verdict. The first
    // unknown-command ack failure then says so explicitly, so the warning at startup and the error at
    // runtime read as one story rather than two unrelated lines.
    private bool _probeWasInconclusive;

    // When non-null, this listener consumes over a tenant's dedicated multiplexer (broker-per-tenant)
    // instead of the transport's shared connection. GH-3309.
    private readonly IConnectionMultiplexer? _connection;

    // Non-null on a Durable listener only: gives an entry without a Wolverine id field the id of its position in
    // the stream, so a reclaimed or re-read entry is refused by the inbox instead of handled again
    internal RedisStreamEntryIdentity? EntryIdentity { get; }

    public RedisStreamListener(RedisTransport transport, RedisStreamEndpoint endpoint,
        IWolverineRuntime runtime, IReceiver receiver, IConnectionMultiplexer? connection = null)
    {
        _transport = transport;
        _endpoint = endpoint;
        _runtime = runtime;
        _receiver = receiver;
        _connection = connection;
        _logger = runtime.LoggerFactory.CreateLogger<RedisStreamListener>();
        _settings = runtime.DurabilitySettings;

        // Generate stable consumer name: service name + node number (+ machine) by default,
        // or use endpoint-level override if specified.
        _consumerName = _transport.ComputeConsumerName(_runtime, _endpoint);

        // Only the durable inbox deduplicates on Envelope.Id. Every other mode hands the entry straight to its
        // handler, where a derived id would buy nothing and cost a hash per message.
        EntryIdentity = endpoint.Mode == EndpointMode.Durable && !string.IsNullOrEmpty(endpoint.ConsumerGroup)
            ? RedisStreamEntryIdentity.For(transport, endpoint, connection)
            : null;

        Address = endpoint.Uri;
    }

    public Uri Address { get; }
    public ListeningStatus Status => _status;
    public IHandlerPipeline? Pipeline => _receiver.Pipeline;

    // GH-3231: surface the StackExchange.Redis multiplexer connection state. The XREADGROUP poll loop runs over a
    // long-lived, auto-reconnecting multiplexer, so this lets external monitors see a listener whose multiplexer is
    // down even though ListeningStatus still reports Accepting.
    public TransportConnectionState ConnectionState =>
        getDatabase().Multiplexer.IsConnected
            ? TransportConnectionState.Connected
            : TransportConnectionState.Disconnected;

    private IDatabase getDatabase() =>
        _connection?.GetDatabase(_endpoint.DatabaseId) ?? _transport.GetDatabase(database: _endpoint.DatabaseId);

    // GH-3236: surface the consumer loop's liveness (heartbeat + faulted/hung detection) for EndpointHealthSnapshot.
    public ReceiveLoopStatus ReceiveLoopStatus => _loop?.ReceiveLoopStatus ?? ReceiveLoopStatus.NotStarted;
    public DateTimeOffset? LastReceiveLoopActivityAt => _loop?.LastReceiveLoopActivityAt;

    // GH-7118. Only a native ack listener: it settles each message once it is handled, so stopping the listener would
    // hand its backlog back to the consumer group. The other modes settle on receipt and are stopped as before
    bool IPausesForBackPressure.PausesForBackPressure => _endpoint.Mode == EndpointMode.NativeAck;

    // The polling loop for scheduled messages goes on: it only moves due messages back onto the stream
    ValueTask IPausesForBackPressure.PauseForBackPressureAsync()
    {
        _loop?.Pause();
        return ValueTask.CompletedTask;
    }

    ValueTask IPausesForBackPressure.ResumeAfterBackPressureAsync()
    {
        _loop?.Resume();
        return ValueTask.CompletedTask;
    }

    internal bool DeleteOnAck => _transport.DeleteStreamEntryOnAck;

    /// <summary>
    ///     GH-5811. The envelope header naming the one consumer group a requeued or natively rescheduled copy is
    ///     meant for. It goes on the stream as the <see cref="RequeueGroupField" /> field.
    /// </summary>
    internal const string RequeueGroupHeader = "requeue-group";

    /// <summary>
    ///     GH-5811. The stream entry field carrying <see cref="RequeueGroupHeader" />. A listener in any other
    ///     consumer group settles an entry that carries it without handling it. An entry without it is for every
    ///     group, exactly as before.
    /// </summary>
    internal const string RequeueGroupField = "wolverine-" + RequeueGroupHeader;

    /// <summary>
    ///     GH-4058. <c>DeleteStreamEntryOnAck(true)</c> settles with <c>XACKDEL</c>, which arrived in Redis 8.2.
    ///     An older server answers <c>ERR unknown command 'XACKDEL'</c> to every single ack, so the entries pile
    ///     up in the consumer group's pending list forever: under auto-claim they are redelivered and reprocessed
    ///     without end, and without it they leak. There is no honest fallback -- <c>XACK</c> plus <c>XDEL</c> is
    ///     not the same operation, because <c>XDEL</c> drops the entry for every consumer group on the stream
    ///     rather than only this one, which is precisely why <c>XACKDEL</c> exists. So refuse to start instead.
    /// </summary>
    private async Task assertDeleteOnAckIsSupportedAsync()
    {
        if (!DeleteOnAck) return;

        var supported = await RedisStreamCapabilities.SupportsXackDelAsync(getDatabase());

        if (supported == false)
        {
            throw new InvalidOperationException(
                $"The Redis transport is configured with DeleteStreamEntryOnAck(true), but the Redis server behind stream '{_endpoint.StreamKey}' (db {_endpoint.DatabaseId}) does not support the {RedisStreamCapabilities.XackDel} command that setting requires. {RedisStreamCapabilities.XackDel} was added in Redis 8.2; on an older server every acknowledgement fails and no message on this listener is ever settled. Upgrade the server to Redis 8.2 or later, or call DeleteStreamEntryOnAck(false) to acknowledge with XACK and leave the entries in the stream. Wolverine deliberately does not fall back to XACK plus XDEL, because XDEL removes the entry for every consumer group on the stream rather than only this one.");
        }

        if (supported == null)
        {
            // GH-4521: name the consequence, not just the uncertainty. If the probe was wrong the listener
            // consumes happily and settles nothing, which looks like a healthy endpoint that redelivers forever.
            _probeWasInconclusive = true;

            _logger.LogWarning(
                "Unable to confirm that the Redis server behind stream {StreamKey} (db {DatabaseId}) supports the {Command} command required by DeleteStreamEntryOnAck(true). Starting anyway, but if the server is older than Redis 8.2 every acknowledgement will fail, entries will accumulate in the pending list of consumer group {ConsumerGroup} indefinitely, and the listener will look healthy while redelivering the same entries. Watch for an error naming that command on the first settle.",
                _endpoint.StreamKey, _endpoint.DatabaseId, RedisStreamCapabilities.XackDel, _endpoint.ConsumerGroup);
        }
    }

    /// <summary>
    ///     The one place that settles a stream entry for this consumer group, so the <c>DeleteOnAck</c> choice
    ///     cannot drift between the complete, requeue, and dead-letter paths.
    /// </summary>
    private Task acknowledgeAsync(IDatabase db, string entryId)
    {
        return DeleteOnAck
            ? db.StreamAcknowledgeAndDeleteAsync(_endpoint.StreamKey, _endpoint.ConsumerGroup!,
                StreamTrimMode.Acknowledged, entryId)
            : db.StreamAcknowledgeAsync(_endpoint.StreamKey, _endpoint.ConsumerGroup!, entryId);
    }

    /// <summary>
    ///     GH-4058. A one-off ack failure is a warning -- the entry stays pending and gets redelivered. Redis
    ///     rejecting the command as unknown is not: it means nothing on this listener is being acknowledged, and
    ///     nothing ever will be, so it is logged at Error with the fix in the message.
    /// </summary>
    private void logAckFailure(Exception ex, Envelope envelope, string context)
    {
        if (RedisStreamCapabilities.IsUnknownCommandFailure(ex))
        {
            var probeNote = _probeWasInconclusive
                ? " The startup capability probe for this command was inconclusive and warned that this could happen; this is that failure."
                : string.Empty;

            _logger.LogError(ex,
                "Redis rejected the acknowledgement command for stream {StreamKey} (db {DatabaseId}) as unknown while {Context} envelope {EnvelopeId}. No message on this listener is being acknowledged, and entries will accumulate in the pending list of consumer group {ConsumerGroup} indefinitely. DeleteStreamEntryOnAck(true) requires {Command}, which needs Redis 8.2 or later; upgrade the server or call DeleteStreamEntryOnAck(false).{ProbeNote}",
                _endpoint.StreamKey, _endpoint.DatabaseId, context, envelope.Id, _endpoint.ConsumerGroup,
                RedisStreamCapabilities.XackDel, probeNote);
        }
        else
        {
            _logger.LogWarning(ex,
                "Error ACKing Redis stream message on {StreamKey} while {Context} envelope {EnvelopeId}",
                _endpoint.StreamKey, context, envelope.Id);
        }
    }

    // ISupportDeadLetterQueue implementation
    public bool NativeDeadLetterQueueEnabled => _endpoint.NativeDeadLetterQueueEnabled;
    
    public async Task MoveToErrorsAsync(Envelope envelope, Exception exception)
    {
        try
        {
            var database = getDatabase();
            
            // Stamp the standard failure metadata (GH-3474) so the serialized envelope
            // round-trips it, then serialize
            DeadLetterQueueConstants.StampFailureMetadata(envelope, exception);
            var serializedEnvelope = EnvelopeSerializer.Serialize(envelope);

            // Build the dead letter entry with error information
            var fields = new List<NameValueEntry>
            {
                new("envelope", serializedEnvelope),
                new(DeadLetterQueueConstants.ExceptionTypeHeader, exception.GetType().FullName ?? "Unknown"),
                new(DeadLetterQueueConstants.ExceptionMessageHeader, exception.Message ?? ""),
                new(DeadLetterQueueConstants.ExceptionStackHeader, DeadLetterQueueConstants.TruncateStackTrace(exception.StackTrace)),
                new(DeadLetterQueueConstants.FailedAtHeader, _settings.Clock.GetUtcNow().ToUnixTimeMilliseconds().ToString()),
                new("message-type", envelope.MessageType ?? "Unknown"),
                new("envelope-id", envelope.Id.ToString()),
                new("attempts", envelope.Attempts.ToString())
            };

            if (envelope.Destination != null)
            {
                fields.Add(new(DeadLetterQueueConstants.OriginalDestinationHeader, envelope.Destination.ToString()));
            }
            
            // Add the dead letter entry to the dead letter stream
            var deadLetterMessageId = await database.StreamAddAsync(_endpoint.DeadLetterQueueKey, fields.ToArray());
            
            _logger.LogInformation("Moved envelope {EnvelopeId} to dead letter queue {DeadLetterKey} with message ID {DeadLetterMessageId}. Exception: {ExceptionType}: {ExceptionMessage}",
                envelope.Id, _endpoint.DeadLetterQueueKey, deadLetterMessageId, exception.GetType().Name, exception.Message);
            
            // Acknowledge the original message if we have the Redis entry ID
            if (envelope.Headers.TryGetValue(RedisEnvelopeMapper.RedisEntryIdHeader, out var idString) && !string.IsNullOrEmpty(idString))
            {
                try
                {
                    await acknowledgeAsync(database, idString!);
                }
                catch (Exception ackEx)
                {
                    logAckFailure(ackEx, envelope, "acknowledging after a move to the dead letter queue");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to move envelope {EnvelopeId} to dead letter queue {DeadLetterKey}",
                envelope.Id, _endpoint.DeadLetterQueueKey);
            throw;
        }
    }

    // ISupportNativeScheduling implementation
    public async ValueTask InitializeAsync()
    {
        // GH-4058: reject a DeleteStreamEntryOnAck(true) that this server cannot honor before we provision
        // anything. Left unchecked it is a total, silent failure -- every settle throws and nothing is ever
        // acknowledged -- so it is not something to discover one warning at a time in production.
        await assertDeleteOnAckIsSupportedAsync();

        // Only create resources at listener init time if AutoProvision is enabled. Provision the consumer
        // group over THIS listener's connection so a tenant listener creates its group on the tenant's own
        // server (broker-per-tenant), not the shared one. GH-3309.
        // GH-6797. The per-node reply stream is Wolverine's own, as Rabbit MQ's auto-delete reply queue is, and
        // nothing else would ever create it: with AutoProvision off the host refused to start over it
        if (_transport.AutoProvision || _endpoint.IsSystemReplyStream)
        {
            await EnsureGroupExistsAsync(getDatabase());
        }
        else
        {
            // Fail-fast if the required consumer group (or stream) is missing when AutoProvision is disabled.
            if (_endpoint.IsListener && !string.IsNullOrEmpty(_endpoint.ConsumerGroup))
            {
                try
                {
                    var db = getDatabase();
                    var groups = await db.StreamGroupInfoAsync(_endpoint.StreamKey);
                    var exists = groups?.Any(g => g.Name == _endpoint.ConsumerGroup) ?? false;
                    if (!exists)
                    {
                        throw new InvalidOperationException($"Redis consumer group '{_endpoint.ConsumerGroup}' for stream '{_endpoint.StreamKey}' (db {_endpoint.DatabaseId}) does not exist, and AutoProvision is disabled. Enable AutoProvision() or run AddResourceSetupOnStartup() to create it.");
                    }
                }
                catch (RedisServerException ex) when (ex.Message.Contains("no such key", StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"Redis stream '{_endpoint.StreamKey}' (db {_endpoint.DatabaseId}) does not exist, and AutoProvision is disabled. Create the stream and consumer group '{_endpoint.ConsumerGroup}' or enable AutoProvision()/AddResourceSetupOnStartup().", ex);
                }
            }
        }

        // Start processing loops
        if (_status == ListeningStatus.Stopped)
        {
            _logger.LogInformation("Starting Redis stream listener for {StreamKey} with consumer group {ConsumerGroup} and consumer {ConsumerName}",
                _endpoint.StreamKey, _endpoint.ConsumerGroup, _consumerName);

            _status = ListeningStatus.Accepting;

            // Start the consumer loop on the shared BackgroundReceiveLoop. The idle delay is the endpoint's
            // BlockTimeout, matching the previous "no messages -> wait BlockTimeout before polling again" behavior.
            _autoClaimWatch.Restart();
            _loop = new BackgroundReceiveLoop(Address, _logger, pollOnceAsync, _cancellation.Token,
                _endpoint.BlockTimeoutMilliseconds.Milliseconds())
            {
                // GH-4521. A stream or consumer group that goes missing while the app runs -- dropped by an
                // operator, or a Redis/emulator restarted empty -- is exactly GH-4215's "the broker entity does
                // not exist": the loop is alive, no retry of the receive itself can succeed, and it heals the
                // moment the entity is back. Classifying it here makes the condition visible on
                // EndpointHealthSnapshot, and so to health checks, wolverine-diagnostics and CritterWatch.
                //
                // Only reachable on the AutoProvision-off path: pollOnceAsync still handles the AutoProvision
                // case inline with its own fast create-and-retry, because EntityMissing carries a deliberate
                // 5-second backoff (BackgroundReceiveLoop.backoffFor) and routing the self-healing case through
                // it would turn a 200ms startup blip into a 5-second stall.
                IsEntityMissing = IsMissingStreamOrGroup,

                // GH-6803: an ACL refusal (NOPERM) is not a blip worth retrying once a second
                IsNotAuthorized = IsNotPermitted

                // No RedeclareAsync: with AutoProvision off, re-creating a consumer group the application did
                // not create is not Wolverine's call to make. The loop keeps retrying and reporting
                // EntityMissing until an operator creates it, and then heals on its own.
            };
            _loop.Start();

            // Start the scheduled messages polling loop
            _scheduledTask = Task.Run(LookForScheduledMessagesAsync, _cancellation.Token);
        }
    }

    public async ValueTask StopAsync()
    {
        if (_status == ListeningStatus.Stopped)
        {
            return;
        }

        _logger.LogInformation("Stopping Redis stream listener for {StreamKey}", _endpoint.StreamKey);

        _status = ListeningStatus.Stopped;
        await _cancellation.CancelAsync();

        if (_loop != null)
        {
            await _loop.StopAsync(TimeSpan.FromSeconds(10));
        }
        
        if (_scheduledTask != null)
        {
            try
            {
                await _scheduledTask.WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TaskCanceledException)
            {
                // Expected when cancellation token is used
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error while stopping scheduled task for stream {StreamKey}", _endpoint.StreamKey);
            }
        }
    }

    public async ValueTask CompleteAsync(Envelope envelope)
    {
        try
        {
            if (!envelope.Headers.TryGetValue(RedisEnvelopeMapper.RedisEntryIdHeader, out var idString) || string.IsNullOrEmpty(idString))
            {
                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("No Redis stream id header present for envelope {EnvelopeId}; skipping ACK", envelope.Id);
                }

                return;
            }

            await acknowledgeAsync(getDatabase(), idString!);

            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Acknowledged Redis stream message {StreamId} on {StreamKey}", idString, _endpoint.StreamKey);
            }
        }
        catch (Exception ex)
        {
            logAckFailure(ex, envelope, "completing");
        }
    }

    /// <summary>
    ///     GH-4028. Redis-native scheduled retries for the non-durable modes: the message is parked in the
    ///     stream's scheduled sorted set and the polling loop puts it back on the stream when it is due. A
    ///     Durable listener deliberately reports <c>false</c> here so the scheduled retry goes through the
    ///     inbox like every other durable transport -- a listener-level reschedule bypasses the inbox
    ///     entirely, and re-adding the same envelope id to the stream would collide with the inbox row on
    ///     redelivery and be discarded as a duplicate.
    /// </summary>
    public bool NativeSchedulingEnabled => _endpoint.Mode != EndpointMode.Durable;

    public async Task MoveToScheduledUntilAsync(Envelope envelope, DateTimeOffset time)
    {
        envelope.ScheduledTime = time;

        // GH-5811: the parked copy goes back on the shared stream when it is due, so address it to this group
        addressToThisGroup(envelope);

        // Park the copy first, then settle the original: a crash in between costs a duplicate, not a loss
        await _endpoint.ScheduleRetryAsync(envelope, _cancellation.Token);
        await CompleteAsync(envelope);
    }

    /// <summary>
    ///     Puts a copy of the entry at the tail of the stream and then acknowledges the original. GH-5769: in
    ///     that order, and a failure of either step is thrown to the caller, whose retry block retries the
    ///     requeue. Acknowledging first lost the message whenever the <c>XADD</c> failed or the process exited
    ///     in between, because an acknowledged entry is no longer pending and <c>XAUTOCLAIM</c> cannot recover
    ///     it. Now a failed add leaves the original pending, and the worst case is a duplicate, not a loss.
    /// </summary>
    public async ValueTask DeferAsync(Envelope envelope)
    {
        var db = getDatabase();
        var streamEnvelope = envelope as RedisStreamEnvelope;

        // A retry after a failed acknowledgement must not add a second copy
        if (streamEnvelope is not { RequeueCopyAdded: true })
        {
            try
            {
                _endpoint.EnvelopeMapper ??= _endpoint.BuildMapper(_runtime);

                // GH-5811: the copy is a new entry on a stream every consumer group reads, but it is a retry
                // for this group alone
                addressToThisGroup(envelope);

                var fields = new List<NameValueEntry>();
                _endpoint.EnvelopeMapper.MapEnvelopeToOutgoing(envelope, fields);
                writeRequeueGroup(envelope, fields);
                var newId = await db.StreamAddAsync(_endpoint.StreamKey, fields.ToArray());

                if (streamEnvelope != null)
                {
                    streamEnvelope.RequeueCopyAdded = true;
                }

                if (_logger.IsEnabled(LogLevel.Debug))
                {
                    _logger.LogDebug("Requeued envelope {EnvelopeId} to Redis stream {StreamKey} as new entry {NewId}",
                        envelope.Id, _endpoint.StreamKey, newId);
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Failed to add the requeued copy of envelope {EnvelopeId} to Redis stream {StreamKey}; the original entry stays pending",
                    envelope.Id, _endpoint.StreamKey);
                throw;
            }
        }

        if (envelope.Headers.TryGetValue(RedisEnvelopeMapper.RedisEntryIdHeader, out var idString) && !string.IsNullOrEmpty(idString))
        {
            try
            {
                await acknowledgeAsync(db, idString!);
            }
            catch (Exception ackEx)
            {
                logAckFailure(ackEx, envelope, "acknowledging after a requeue");
                throw;
            }
        }
    }

    private void addressToThisGroup(Envelope envelope)
    {
        if (!string.IsNullOrEmpty(_endpoint.ConsumerGroup))
        {
            envelope.Headers[RequeueGroupHeader] = _endpoint.ConsumerGroup;
        }
    }

    /// <summary>
    ///     GH-5811. Writes the addressed group as its own field whatever the mapper did with the header, because
    ///     the listener reads that field from the raw entry, before (and independently of) any custom mapper.
    /// </summary>
    private static void writeRequeueGroup(Envelope envelope, List<NameValueEntry> fields)
    {
        if (!envelope.Headers.TryGetValue(RequeueGroupHeader, out var group) || string.IsNullOrEmpty(group))
        {
            return;
        }

        fields.RemoveAll(x => x.Name == RequeueGroupField);
        fields.Add(new NameValueEntry(RequeueGroupField, group));
    }

    /// <summary>
    ///     GH-5811. The consumer group a requeued or rescheduled entry is addressed to, or <c>null</c> for an
    ///     ordinary entry, which is for every group on the stream.
    /// </summary>
    internal static string? RequeueGroupOf(StreamEntry entry)
    {
        foreach (var nv in entry.Values)
        {
            if (nv.Name == RequeueGroupField)
            {
                return nv.Value.ToString();
            }
        }

        return null;
    }

    /// <summary>
    ///     GH-5811. <c>true</c> when the entry is another consumer group's requeued or rescheduled copy. It is
    ///     settled for this group (<c>XACK</c>, or <c>XACKDEL</c> under <c>DeleteStreamEntryOnAck</c>, which only
    ///     removes it once every group has settled it) and not handled. A failed settle leaves it pending, and
    ///     <c>XAUTOCLAIM</c> brings it back here to be skipped again.
    /// </summary>
    private async Task<bool> skipIfForAnotherGroupAsync(IDatabase database, StreamEntry entry)
    {
        var group = RequeueGroupOf(entry);
        if (group == null || string.IsNullOrEmpty(_endpoint.ConsumerGroup) ||
            string.Equals(group, _endpoint.ConsumerGroup, StringComparison.Ordinal))
        {
            return false;
        }

        if (_logger.IsEnabled(LogLevel.Debug))
        {
            _logger.LogDebug(
                "Skipping Redis stream entry {StreamMessageId} on {StreamKey} in consumer group {ConsumerGroup}: it is a requeued copy addressed to consumer group {AddressedGroup}",
                entry.Id, _endpoint.StreamKey, _endpoint.ConsumerGroup, group);
        }

        try
        {
            await acknowledgeAsync(database, entry.Id!);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Error settling Redis stream entry {StreamMessageId} on {StreamKey} in consumer group {ConsumerGroup}, a requeued copy addressed to consumer group {AddressedGroup}; it stays pending and will be skipped again",
                entry.Id, _endpoint.StreamKey, _endpoint.ConsumerGroup, group);
        }

        return true;
    }

    /// <summary>
    ///     GH-5769. <c>true</c> once the copy is on the stream, even if acknowledging the original then failed:
    ///     the caller must not run the message itself as well, and the still-pending original costs at most a
    ///     duplicate through <c>XAUTOCLAIM</c>. <c>false</c> when the copy could not be added, so the caller
    ///     keeps the message while the original entry stays pending.
    /// </summary>
    public async Task<bool> TryRequeueAsync(Envelope envelope)
    {
        try
        {
            await DeferAsync(envelope);
            return true;
        }
        catch (Exception)
        {
            // DeferAsync already logged the failure
            return envelope is RedisStreamEnvelope { RequeueCopyAdded: true };
        }
    }

    private readonly Stopwatch _replyStreamExpiryWatch = new();

    // GH-6797. Every Solo restart and serverless cold start used to leave a reply stream and consumer group behind
    // that Redis kept forever. The stream now carries an expiry, refreshed here at a sixth of its length while the
    // node lives, so a node that dies without a graceful shutdown leaves it behind for that long at most
    private async Task refreshReplyStreamExpiryAsync(IDatabase db, bool force)
    {
        var expiry = _transport.ReplyStreamExpiry;
        if (expiry <= TimeSpan.Zero) return;

        if (!force && _replyStreamExpiryWatch.IsRunning && _replyStreamExpiryWatch.Elapsed < expiry / 6) return;

        _replyStreamExpiryWatch.Restart();

        try
        {
            await db.KeyExpireAsync(_endpoint.StreamKey, expiry);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            _logger.LogWarning(e, "Could not refresh the expiry of reply stream {StreamKey}", _endpoint.StreamKey);
        }
    }

    private async Task EnsureGroupExistsAsync(IDatabase db)
    {
        if (string.IsNullOrEmpty(_endpoint.ConsumerGroup)) return;
        if (!_transport.AutoProvision && !_endpoint.IsSystemReplyStream) return;

        try
        {
            // Use the endpoint's StartFrom setting to determine position
            var startPosition = _endpoint.StartFrom == StartFrom.Beginning ? "0-0" : "$";
            await db.StreamCreateConsumerGroupAsync(_endpoint.StreamKey, _endpoint.ConsumerGroup, startPosition, true);
            _logger.LogInformation("Ensured consumer group {Group} exists for stream {StreamKey}", _endpoint.ConsumerGroup, _endpoint.StreamKey);

            if (_endpoint.IsSystemReplyStream)
            {
                await refreshReplyStreamExpiryAsync(db, force: true);
            }
        }
        catch (RedisServerException ex) when (ex.Message.Contains("BUSYGROUP"))
        {
            // Group already exists, nothing to do
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to ensure consumer group {Group} exists for stream {StreamKey}", _endpoint.ConsumerGroup, _endpoint.StreamKey);
        }
    }

    private async Task<StreamEntry[]> ReadEntriesAsync(IDatabase database, bool useAutoClaim)
    {
        if (useAutoClaim)
        {
            var minIdleMs = (int)_endpoint.AutoClaimMinIdle.TotalMilliseconds;
            // XAUTOCLAIM for pending messages
            var result = await database.StreamAutoClaimAsync(
                _endpoint.StreamKey,
                _endpoint.ConsumerGroup!,
                _consumerName,
                minIdleMs,
                "0-0", // start from the beginning of PEL
                _endpoint.BatchSize);

            _logger.LogDebug(
                "XAUTOCLAIM on {StreamKey}/{Group} (minIdle={MinIdle}ms) returned {Count} entries; nextStartId={NextStartId}",
                _endpoint.StreamKey, _endpoint.ConsumerGroup, minIdleMs, result.ClaimedEntries?.Length ?? 0,
                result.NextStartId);

            return result.ClaimedEntries ?? [];
        }

        // Standard XREADGROUP for new messages
        return await database.StreamReadGroupAsync(
            _endpoint.StreamKey,
            _endpoint.ConsumerGroup!,
            _consumerName,
            ">", // Read new messages not yet delivered to this consumer group
            count: _endpoint.BatchSize,
            noAck: false);
    }

    // One iteration of the consumer loop, driven by BackgroundReceiveLoop. Returns true when it read+processed
    // entries (loop continues immediately), false when idle (loop applies the BlockTimeout idle delay).
    private async Task<bool> pollOnceAsync(CancellationToken token)
    {
        var database = getDatabase();

        try
        {
            if (_endpoint.IsSystemReplyStream)
            {
                await refreshReplyStreamExpiryAsync(database, force: false);
            }

            // Determine if it's time to use AutoClaim instead of regular read
            var shouldUseAutoClaim = _endpoint.AutoClaimEnabled &&
                                     _autoClaimWatch.Elapsed >= _endpoint.AutoClaimPeriod;

            // Read from either XREADGROUP or XAUTOCLAIM
            var streamResults = await ReadEntriesAsync(database, shouldUseAutoClaim);

            if (shouldUseAutoClaim)
            {
                _autoClaimWatch.Restart();
                _logger.LogDebug("Used XAUTOCLAIM for {StreamKey}, found {Count} entries",
                    _endpoint.StreamKey, streamResults.Length);
            }
            else
            {
                _logger.LogDebug("Read {Count} entries from {StreamKey} for group {Group} consumer {Consumer}",
                    streamResults.Length, _endpoint.StreamKey, _endpoint.ConsumerGroup, _consumerName);
            }

            if (!streamResults.Any())
            {
                // No messages — the loop applies its idle delay (BlockTimeout) before polling again.
                return false;
            }

            // GH-4329: a Durable listener hands the whole read to the receiver at once so the
            // inbox persists it with ONE batched insert instead of a round trip per message --
            // the same batched-arrival shape RabbitMQ got in GH-3492 and Kafka/NATS/Pulsar in
            // GH-4026. (The branch for that wave was even named for Redis, but never touched it.)
            // Every other mode keeps strict one-at-a-time dispatch: their settlement is
            // per-message and there is no shared round trip to amortize.
            if (_endpoint.Mode == EndpointMode.Durable && streamResults.Length > 1)
            {
                await processBatchAsync(database, streamResults, token);
            }
            else
            {
                foreach (var message in streamResults)
                {
                    if (token.IsCancellationRequested)
                    {
                        break;
                    }

                    await ProcessMessage(database, message);
                }
            }

            return true;
        }
        catch (RedisServerException ex) when (IsMissingStreamOrGroup(ex) &&
                                              (_transport.AutoProvision || _endpoint.IsSystemReplyStream))
        {
            // Wolverine owns this group, so recreate it and retry on the next iteration -- unchanged, and
            // deliberately NOT routed through the loop's EntityMissing path. That path carries a flat
            // 5-second backoff (BackgroundReceiveLoop.backoffFor), which is right for an entity only an
            // operator can restore but turns this self-healing 200ms blip into a 5-second stall -- long
            // enough to blow the default 5-second tracked-session timeout in tests and to stall real traffic.
            _logger.LogWarning(ex, "Consumer group or stream missing for {StreamKey}/{Group}. Attempting to create and retry.", _endpoint.StreamKey, _endpoint.ConsumerGroup);
            await EnsureGroupExistsAsync(database);
            await Task.Delay(TimeSpan.FromMilliseconds(200), token);
            return false;
        }

        // GH-4521: with AutoProvision OFF the exception is deliberately NOT caught. It propagates to the
        // BackgroundReceiveLoop, which classifies it through IsEntityMissing -- so the loop reports
        // ReceiveLoopStatus.EntityMissing (visible on EndpointHealthSnapshot, and so to health checks,
        // wolverine-diagnostics and CritterWatch), backs off, throttles the log to the 1st and every 60th
        // failure, and heals back to Running the moment an operator recreates the stream and group.
        //
        // What that replaces: this used to log once at Error, set the listener Stopped, and cancel its own
        // shared token. No exception reached the host, nothing observable said the listener had stopped, and
        // messages on that stream were never read again until the next restart -- even if an operator created
        // the group a minute later.
    }

    /// <summary>
    /// GH-4521. The stream itself is gone ("no such key") or the consumer group on it is ("NOGROUP").
    /// Both are the same thing from the receive loop's point of view: the entity XREADGROUP needs does not
    /// exist, and no amount of retrying the read can conjure it.
    /// </summary>
    /// <summary>
    /// GH-6803. A Redis ACL refusal: the user may not run the command or touch the key
    /// </summary>
    internal static bool IsNotPermitted(Exception e)
    {
        for (var inner = e; inner != null; inner = inner.InnerException)
        {
            if (inner is RedisServerException && inner.Message.StartsWith("NOPERM", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    internal static bool IsMissingStreamOrGroup(Exception e)
    {
        return e is RedisServerException &&
               (e.Message.Contains("NOGROUP", StringComparison.OrdinalIgnoreCase) ||
                e.Message.Contains("no such key", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// GH-4329. One receiver call for the whole read, so a durable endpoint's inbox insert is
    /// batched. An entry that cannot be mapped is skipped rather than failing its neighbours --
    /// unacknowledged, so the consumer group redelivers it, exactly as the per-message path does.
    /// </summary>
    private async Task processBatchAsync(IDatabase database, StreamEntry[] streamResults, CancellationToken token)
    {
        _endpoint.EnvelopeMapper ??= _endpoint.BuildMapper(_runtime);

        var envelopes = new List<Envelope>(streamResults.Length);
        foreach (var streamEntry in streamResults)
        {
            if (token.IsCancellationRequested)
            {
                break;
            }

            try
            {
                if (await skipIfForAnotherGroupAsync(database, streamEntry))
                {
                    continue;
                }

                var envelope = _endpoint.EnvelopeMapper.CreateEnvelope(_endpoint.StreamKey, streamEntry, EntryIdentity);
                envelopes.Add(envelope);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to read message {MessageId} from Redis stream {StreamKey}",
                    streamEntry.Id, _endpoint.StreamKey);
            }
        }

        if (envelopes.Count == 0)
        {
            return;
        }

        await _receiver.ReceivedAsync(this, envelopes.ToArray());
    }

    private async Task ProcessMessage(IDatabase database, StreamEntry streamEntry)
    {
        try
        {
            if (await skipIfForAnotherGroupAsync(database, streamEntry))
            {
                return;
            }

            // Convert Redis stream message to Wolverine envelope using mapper
            _endpoint.EnvelopeMapper ??= _endpoint.BuildMapper(_runtime);

            var envelope = _endpoint.EnvelopeMapper.CreateEnvelope(_endpoint.StreamKey, streamEntry, EntryIdentity);

            // GH-4329: guarded — these run per message, and the params object[] plus the boxed
            // Guid are allocated at the call site before ILogger ever checks IsEnabled
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Received message {EnvelopeId} from Redis stream {StreamKey} (stream message ID: {StreamMessageId})",
                    envelope.Id, _endpoint.StreamKey, streamEntry.Id);
            }

            // Send to Wolverine for processing (this will invoke continuations that may call Complete/Defer)
            await _receiver.ReceivedAsync(this, envelope);

            // Do not ACK here; CompleteAsync/DeferAsync will handle ACK or requeue as appropriate
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug("Processed message {EnvelopeId} from Redis stream {StreamKey}", envelope.Id, _endpoint.StreamKey);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process message {MessageId} from Redis stream {StreamKey}",
                streamEntry.Id, _endpoint.StreamKey);

            // Note: We don't acknowledge failed messages, so they can be retried later
            // Redis will automatically retry unacknowledged messages based on the consumer group configuration
        }
    }


    public async ValueTask DisposeAsync()
    {
        await _cancellation.CancelAsync();
        if (_loop != null)
        {
            await _loop.DisposeAsync();
        }
        _scheduledTask.SafeDispose();
        _cancellation.Dispose();
    }

    private async Task LookForScheduledMessagesAsync()
    {
        // GH-6986. Every wait here ends when the listener stops. StopAsync waits for this loop, and a wait that ignored
        // the cancellation held a stopping listener (and an actor slot on it) for up to ScheduledJobPollingTime
        var token = _cancellation.Token;

        try
        {
            // Add randomness to prevent all nodes from polling at the exact same time
            await Task.Delay(_settings.ScheduledJobFirstExecution, token);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            return;
        }

        var failedCount = 0;

        while (!token.IsCancellationRequested)
        {
            try
            {
                var count = await MoveScheduledToReadyStreamAsync(token);
                if (count > 0)
                {
                    _logger.LogInformation("Propagated {Number} scheduled messages to Redis stream {StreamKey}", count, _endpoint.StreamKey);
                }

                await DeleteExpiredAsync(CancellationToken.None);

                failedCount = 0;

                await Task.Delay(_settings.ScheduledJobPollingTime, token);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                failedCount++;
                var pauseTime = failedCount > 5 ? 1.Seconds() : (failedCount * 100).Milliseconds();

                _logger.LogError(e, "Error while trying to propagate scheduled messages from Redis stream {StreamKey}",
                    _endpoint.StreamKey);

                try
                {
                    await Task.Delay(pauseTime, token);
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    break;
                }
            }
        }
    }

    public async Task<long> MoveScheduledToReadyStreamAsync(CancellationToken cancellationToken)
    {
        var database = getDatabase();
        var scheduledKey = _endpoint.ScheduledMessagesKey;

        try
        {
            // GH-6821. Due on the application's clock, the one the scheduled time was computed on
            var now = _settings.Clock.GetUtcNow().ToUnixTimeMilliseconds();

            // Query only entries whose score <= now (ready to execute), without
            // removing entries that aren't ready yet. This avoids the race condition
            // where a pop-then-re-add temporarily empties the sorted set.
            // WithScores so that an entry we claim but then fail to hand off to the stream can be
            // restored at its original due time instead of being dropped (GH-3613).
            var readyEntries = await database.SortedSetRangeByScoreWithScoresAsync(
                scheduledKey,
                double.NegativeInfinity,
                now,
                take: 100,
                order: Order.Ascending);

            if (readyEntries.Length == 0)
            {
                return 0;
            }

            _logger.LogDebug(
                "Found {Count} scheduled messages ready for execution in {ScheduledKey}",
                readyEntries.Length,
                scheduledKey);

            long count = 0;

            foreach (var entry in readyEntries)
            {
                if (cancellationToken.IsCancellationRequested) break;

                var serializedEnvelope = entry.Element;
                var claimed = false;

                try
                {
                    // Deserialize BEFORE claiming the entry. Claiming first meant that a payload we
                    // could not read was already gone from the sorted set by the time the catch below
                    // ran, so the message was lost outright (GH-3613).
                    var envelope = EnvelopeSerializer.Deserialize(serializedEnvelope!);

                    // Claim the entry; if another consumer already removed it we skip.
                    claimed = await database.SortedSetRemoveAsync(scheduledKey, serializedEnvelope);
                    if (!claimed) continue;

                    // Add it to the stream
                    _endpoint.EnvelopeMapper ??= _endpoint.BuildMapper(_runtime);
                    var fields = new List<NameValueEntry>();
                    _endpoint.EnvelopeMapper.MapEnvelopeToOutgoing(envelope, fields);

                    // GH-5811: a scheduled retry keeps the consumer group it was parked for. A message scheduled
                    // by a sender carries no group and still goes to every group.
                    writeRequeueGroup(envelope, fields);

                    var messageId = await database.StreamAddAsync(
                        _endpoint.StreamKey,
                        fields.ToArray());

                    count++;

                    _logger.LogDebug(
                        "Moved scheduled message {EnvelopeId} (Attempts={Attempts}) to stream {StreamKey} with message ID {MessageId}",
                        envelope.Id,
                        envelope.Attempts,
                        _endpoint.StreamKey,
                        messageId);
                }
                catch (Exception ex)
                {
                    _logger.LogError(
                        ex,
                        "Error processing scheduled message in {ScheduledKey}, leaving it in place to be retried",
                        scheduledKey);

                    // If we already claimed the entry but failed to hand it to the stream, put it back
                    // rather than dropping it. An entry we never claimed is left where it is.
                    if (claimed)
                    {
                        try
                        {
                            await database.SortedSetAddAsync(scheduledKey, serializedEnvelope, entry.Score);
                        }
                        catch (Exception restoreFailure)
                        {
                            _logger.LogError(restoreFailure,
                                "Unable to restore scheduled message to {ScheduledKey} after a failed hand-off to stream {StreamKey}; the message is lost",
                                scheduledKey, _endpoint.StreamKey);
                        }
                    }
                }
            }

            return count;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error moving scheduled messages from {ScheduledKey} to stream {StreamKey}",
                scheduledKey, _endpoint.StreamKey);
            throw;
        }
    }


    /// <summary>
    ///     A scheduled entry that cannot be deserialized. Counts consecutive read failures per entry in a
    ///     side hash and, once <see cref="RedisTransport.MaxScheduledReadAttempts" /> is reached, moves the
    ///     raw bytes to the dead letter stream and clears them from the scheduled set.
    ///
    ///     <para>The entry is never simply dropped: with dead-lettering disabled (either
    ///     <c>MaxScheduledReadAttempts = 0</c> or an endpoint whose native DLQ is off) it stays in the sorted
    ///     set exactly as GH-3613 left it. See GH-3644.</para>
    /// </summary>
    private async Task handleUnreadableScheduledEntryAsync(IDatabase database, string scheduledKey,
        RedisValue serializedEnvelope, Exception failure)
    {
        var limit = _transport.MaxScheduledReadAttempts;

        if (limit <= 0 || !_endpoint.NativeDeadLetterQueueEnabled)
        {
            _logger.LogWarning(failure,
                "Unable to read a scheduled message in {ScheduledKey} while checking expiration; leaving it in place",
                scheduledKey);
            return;
        }

        var failureKey = _endpoint.UnreadableScheduledMessagesKey;

        long attempts;
        try
        {
            // The payload IS the sorted-set member, so it doubles as a stable hash field. The hash is given
            // the same lifetime bound as a long-lived scheduled entry so a transient blip cannot leak keys.
            attempts = await database.HashIncrementAsync(failureKey, serializedEnvelope);
            await database.KeyExpireAsync(failureKey, TimeSpan.FromDays(7));
        }
        catch (Exception counterFailure)
        {
            // Failing to count must not escalate into losing the message.
            _logger.LogWarning(counterFailure,
                "Unable to record a read failure for a scheduled message in {ScheduledKey}; leaving it in place",
                scheduledKey);
            return;
        }

        if (attempts < limit)
        {
            _logger.LogWarning(failure,
                "Unable to read a scheduled message in {ScheduledKey} while checking expiration (attempt {Attempts} of {Limit}); leaving it in place",
                scheduledKey, attempts, limit);
            return;
        }

        // No Envelope was ever produced, so the usual DeadLetterQueueConstants.StampFailureMetadata path is
        // unavailable. Write the raw payload plus what diagnostics we do have, so an operator can recover
        // the bytes by hand.
        var fields = new List<NameValueEntry>
        {
            new("envelope", serializedEnvelope),
            new(DeadLetterQueueConstants.ExceptionTypeHeader, failure.GetType().FullName ?? "Unknown"),
            new(DeadLetterQueueConstants.ExceptionMessageHeader, failure.Message ?? ""),
            new(DeadLetterQueueConstants.ExceptionStackHeader,
                DeadLetterQueueConstants.TruncateStackTrace(failure.StackTrace)),
            new(DeadLetterQueueConstants.FailedAtHeader,
                _settings.Clock.GetUtcNow().ToUnixTimeMilliseconds().ToString()),
            new(DeadLetterQueueConstants.OriginalDestinationHeader, _endpoint.Uri.ToString()),
            new("message-type", "Unknown"),
            new("unreadable-scheduled-message", "true"),
            new("read-attempts", attempts.ToString())
        };

        try
        {
            var messageId = await database.StreamAddAsync(_endpoint.DeadLetterQueueKey, fields.ToArray());

            // Only stop tracking it once it is safely in the dead letter stream.
            await database.SortedSetRemoveAsync(scheduledKey, serializedEnvelope);
            await database.HashDeleteAsync(failureKey, serializedEnvelope);

            _logger.LogError(failure,
                "A scheduled message in {ScheduledKey} could not be read after {Attempts} attempts and was moved to the dead letter queue {DeadLetterKey} with message ID {MessageId}",
                scheduledKey, attempts, _endpoint.DeadLetterQueueKey, messageId);
        }
        catch (Exception deadLetterFailure)
        {
            _logger.LogError(deadLetterFailure,
                "Unable to move an unreadable scheduled message from {ScheduledKey} to the dead letter queue {DeadLetterKey}; leaving it in place",
                scheduledKey, _endpoint.DeadLetterQueueKey);
        }
    }

    public async Task DeleteExpiredAsync(CancellationToken cancellationToken)
    {
        try
        {
            var database = getDatabase();
            var scheduledKey = _endpoint.ScheduledMessagesKey;
            
            // Get all messages from the scheduled set to check their expiration
            var allMessages = await database.SortedSetRangeByScoreAsync(scheduledKey);
            
            if (allMessages == null || allMessages.Length == 0)
            {
                return;
            }

            var now = _settings.Clock.GetUtcNow();
            var expiredCount = 0;

            foreach (var serializedEnvelope in allMessages)
            {
                try
                {
                    var envelope = EnvelopeSerializer.Deserialize(serializedEnvelope!);

                    // Check if the message has expired
                    if (envelope.DeliverBy.HasValue && envelope.DeliverBy.Value <= now)
                    {
                        await database.SortedSetRemoveAsync(scheduledKey, serializedEnvelope);
                        expiredCount++;
                        
                        _logger.LogDebug("Deleted expired scheduled message {EnvelopeId} from {ScheduledKey}", 
                            envelope.Id, scheduledKey);
                    }
                }
                catch (Exception ex)
                {
                    // Never delete outright. This sweep only exists to evict messages that are genuinely
                    // past their DeliverBy; a message we cannot read is not known to be expired, and
                    // deleting it here silently destroyed scheduled retries that never got a chance to
                    // redeliver or to reach the dead letter queue (GH-3613). But leaving it forever means it
                    // re-warns on every sweep and can never be cleared, so an entry that fails to read
                    // repeatedly is dead-lettered instead (GH-3644).
                    await handleUnreadableScheduledEntryAsync(database, scheduledKey, serializedEnvelope, ex);
                }
            }

            if (expiredCount > 0)
            {
                _logger.LogInformation("Deleted {Count} expired scheduled messages from {ScheduledKey}", 
                    expiredCount, scheduledKey);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error deleting expired messages from {ScheduledKey}", _endpoint.ScheduledMessagesKey);
        }
    }
}
