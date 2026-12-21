using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.RabbitMQ.Internal;

/// <summary>
/// GH-6049. Recovers the dead letter queues of ONE Rabbit MQ broker over that broker's own connection, with a
/// channel per queue, so a queue that fails to consume (a 404, a deleted queue) never stops the other queues,
/// and is retried with a backoff rather than abandoned for the life of the process. GH-6072: a broker with tenants
/// (<c>AddTenant()</c>) also gets one of these per tenant, over the tenant's own connection, for the dead letter
/// queues that the broker's tenant aware queues dead letter into in that tenant's virtual host
/// </summary>
internal sealed class DeadLetterQueueRecoveryConsumer
{
    private readonly RabbitMqTransport _transport;
    private readonly RabbitMqTransport _connectionSource;
    private readonly string? _tenantId;
    private readonly IReadOnlyList<string>? _queueNames;
    private readonly string _brokerDescription;
    private readonly DeadLetterQueueRecoverySettings _settings;
    private readonly IWolverineRuntime _runtime;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<string, IChannel> _channels = new();
    private readonly SemaphoreSlim _connecting = new(1, 1);
    private IConnection? _connection;
    private volatile bool _closed;

    public DeadLetterQueueRecoveryConsumer(RabbitMqTransport transport, DeadLetterQueueRecoverySettings settings,
        IWolverineRuntime runtime, ILogger logger)
    {
        _transport = transport;
        _connectionSource = transport;
        _settings = settings;
        _runtime = runtime;
        _logger = logger;
        _brokerDescription = transport.Protocol;
    }

    /// <summary>
    /// GH-6072. Recovers <paramref name="queueNames"/> in the virtual host (or broker) of <paramref name="tenant"/>,
    /// over the tenant's own connection, and stamps every recovered dead letter with the tenant id
    /// </summary>
    internal DeadLetterQueueRecoveryConsumer(RabbitMqTransport parent, RabbitMqTenant tenant,
        IReadOnlyList<string> queueNames, DeadLetterQueueRecoverySettings settings, IWolverineRuntime runtime,
        ILogger logger)
    {
        _transport = parent;
        _connectionSource = tenant.Transport;
        _tenantId = tenant.TenantId;
        _queueNames = queueNames;
        _settings = settings;
        _runtime = runtime;
        _logger = logger;
        _brokerDescription = $"{parent.Protocol}' tenant '{tenant.TenantId}";
    }

    /// <summary>
    /// GH-6072. One consumer per tenant of <paramref name="parent"/>, each over the tenant's own connection, for the
    /// dead letter queues in <see cref="TenantDeadLetterQueueNames"/>. None when the broker has no tenants or no
    /// tenant aware queue dead letters into a recovered queue
    /// </summary>
    internal static IEnumerable<DeadLetterQueueRecoveryConsumer> ForTenants(RabbitMqTransport parent,
        DeadLetterQueueRecoverySettings settings, IWolverineRuntime runtime, ILogger logger)
    {
        if (!parent.Tenants.Any()) return [];

        var queueNames = TenantDeadLetterQueueNames(parent, settings);
        if (queueNames.Count == 0) return [];

        return parent.Tenants
            .Select(tenant => new DeadLetterQueueRecoveryConsumer(parent, tenant, queueNames, settings, runtime, logger))
            .ToArray();
    }

    /// <summary>
    /// GH-6072. The dead letter queues to recover in each tenant's virtual host: the broker's own recovered queues
    /// (<see cref="DeadLetterQueueRecoverySettings.QueueNames"/>, or the broker's <see cref="RabbitMqTransport.DeadLetterQueue"/>)
    /// that a tenant aware listening queue dead letters into. A tenant listener uses the same queue, and so the same
    /// dead letter queue name, as the broker's own listener, only over the tenant's connection. A global listener
    /// only listens on the broker's own connection, so its dead letter queue never fills in a tenant's virtual host
    /// </summary>
    internal static IReadOnlyList<string> TenantDeadLetterQueueNames(RabbitMqTransport parent,
        DeadLetterQueueRecoverySettings settings)
    {
        var recovered = settings.QueueNames.Count > 0
            ? settings.QueueNames.Distinct().ToArray()
            : [parent.DeadLetterQueue.QueueName];

        var tenantAware = parent.Queues
            .Where(x => x.IsListener && x.Role == EndpointRole.Application &&
                        x.TenancyBehavior == TenancyBehavior.TenantAware)
            .Where(x => x.DeadLetterQueue != null && x.DeadLetterQueue.Mode != DeadLetterQueueMode.WolverineStorage)
            .Select(x => x.DeadLetterQueue!.QueueName)
            .ToHashSet();

        return recovered.Where(tenantAware.Contains).ToArray();
    }

    public RabbitMqTransport Transport => _transport;

    /// <summary>
    /// The transport whose connection this consumer reads over: the broker itself, or one of its tenants
    /// </summary>
    internal RabbitMqTransport ConnectionTransport => _connectionSource;

    /// <summary>
    /// The tenant whose virtual host this consumer drains, or null for the broker's own
    /// </summary>
    internal string? TenantId => _tenantId;

    public TimeSpan InitialRetryDelay { get; set; } = TimeSpan.FromSeconds(1);
    public TimeSpan MaximumRetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    internal IConnection? Connection => _connection;

    internal IReadOnlyDictionary<string, IChannel> Channels => _channels;

    public IReadOnlyList<string> QueueNames => _queueNames ?? (_settings.QueueNames.Count > 0
        ? _settings.QueueNames.Distinct().ToArray()
        : [_transport.DeadLetterQueue.QueueName]);

    /// <summary>
    /// Only for tests that need a connection and channel the consumer did not open itself
    /// </summary>
    internal void Attach(IConnection connection, string queueName, IChannel channel)
    {
        _connection = connection;
        _channels[queueName] = channel;
    }

    /// <summary>
    /// Consumes every dead letter queue until <paramref name="stoppingToken"/> is cancelled or the consumer is
    /// closed. Never throws
    /// </summary>
    public Task RunAsync(CancellationToken stoppingToken)
    {
        return Task.WhenAll(QueueNames.Select(x => consumeQueueAsync(x, stoppingToken)));
    }

    private async Task consumeQueueAsync(string queueName, CancellationToken stoppingToken)
    {
        var failures = 0;

        while (!stoppingToken.IsCancellationRequested && !_closed)
        {
            IChannel? channel = null;
            try
            {
                var connection = await connectAsync(stoppingToken);
                channel = await connection.CreateChannelAsync(cancellationToken: stoppingToken);

                _channels[queueName] = channel;
                if (_closed)
                {
                    // A stop that ran while this channel was opening could not see it
                    return;
                }

                var shutdown = new TaskCompletionSource<ShutdownEventArgs>(TaskCreationOptions.RunContinuationsAsynchronously);
                channel.ChannelShutdownAsync += (_, args) =>
                {
                    shutdown.TrySetResult(args);
                    return Task.CompletedTask;
                };

                // Only a few dead letters at a time to avoid overwhelming the database
                await channel.BasicQosAsync(0, _settings.PrefetchCount, false, stoppingToken);

                var consumer = new AsyncEventingBasicConsumer(channel);
                var consumingChannel = channel;
                consumer.ReceivedAsync += (_, args) => recoverAsync(consumingChannel, args, stoppingToken);

                await channel.BasicConsumeAsync(queueName, false, consumer, stoppingToken);

                _logger.LogInformation(
                    "Dead letter queue listener started on queue '{QueueName}' of Rabbit MQ broker '{Broker}'. Messages will be recovered to database storage.",
                    queueName, _brokerDescription);

                failures = 0;

                var reason = await shutdown.Task.WaitAsync(stoppingToken);
                if (_closed || stoppingToken.IsCancellationRequested) return;

                _logger.LogWarning(
                    "The dead letter queue listener's channel for queue '{QueueName}' of Rabbit MQ broker '{Broker}' was closed ({Reason}). Consuming again shortly.",
                    queueName, _brokerDescription, reason.ReplyText);
            }
            catch (Exception) when (_closed || stoppingToken.IsCancellationRequested)
            {
                // Normal shutdown
                return;
            }
            catch (Exception e)
            {
                failures++;
                dropConnectionThatWillNotRecover();
                _logger.LogError(e,
                    "Dead letter queue listener failed to consume queue '{QueueName}' of Rabbit MQ broker '{Broker}'. Retrying in {Delay}.",
                    queueName, _brokerDescription, retryDelay(failures));
            }
            finally
            {
                if (channel != null && _channels.TryRemove(new KeyValuePair<string, IChannel>(queueName, channel)))
                {
                    await closeChannelAsync(channel, CancellationToken.None);
                }
            }

            try
            {
                await Task.Delay(retryDelay(Math.Max(failures, 1)), stoppingToken);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private TimeSpan retryDelay(int failures)
    {
        var multiplier = Math.Pow(2, Math.Min(failures - 1, 16));
        var delay = TimeSpan.FromMilliseconds(InitialRetryDelay.TotalMilliseconds * multiplier);
        return delay > MaximumRetryDelay ? MaximumRetryDelay : delay;
    }

    private void dropConnectionThatWillNotRecover()
    {
        // A connection the application closed, or one without automatic recovery, never comes back by itself
        var connection = _connection;
        if (connection == null || connection.IsOpen) return;

        var willRecover = _connectionSource.ConnectionFactory?.AutomaticRecoveryEnabled == true &&
                          connection.CloseReason?.Initiator != ShutdownInitiator.Application;
        if (willRecover) return;

        if (Interlocked.CompareExchange(ref _connection, null, connection) == connection)
        {
            disposeQuietly(connection, "connection");
        }
    }

    private async Task<IConnection> connectAsync(CancellationToken stoppingToken)
    {
        // The connection recovers itself after a network failure, so it is created once and shared by every queue
        var existing = _connection;
        if (existing != null) return existing;

        await _connecting.WaitAsync(stoppingToken);
        try
        {
            if (_connection != null) return _connection;

            var connection = await _connectionSource.CreateConnectionAsync();
            _connection = connection;

            if (_closed)
            {
                // A stop that ran while this connection was opening could not see it
                await closeConnectionAsync(CancellationToken.None);
                throw new OperationCanceledException("The dead letter queue listener is stopping");
            }

            return connection;
        }
        finally
        {
            _connecting.Release();
        }
    }

    private async Task recoverAsync(IChannel channel, BasicDeliverEventArgs args, CancellationToken stoppingToken)
    {
        try
        {
            await processDeadLetterAsync(args, stoppingToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to process dead letter message from RabbitMQ DLQ");

            try
            {
                // Requeue the message so we don't lose it
                await channel.BasicNackAsync(args.DeliveryTag, false, true, stoppingToken);
            }
            catch (Exception nackFailure) when (isShutdownException(nackFailure))
            {
                // The channel closed underneath us, and RabbitMQ requeues anything left unacked anyway
                _logger.LogDebug(nackFailure,
                    "The dead letter queue listener's channel closed before a dead letter could be requeued. Rabbit MQ requeues it.");
            }
            catch (Exception nackFailure)
            {
                _logger.LogWarning(nackFailure, "Failed to requeue a dead letter after its recovery failed");
            }

            return;
        }

        try
        {
            await channel.BasicAckAsync(args.DeliveryTag, false, stoppingToken);
        }
        catch (Exception ackFailure) when (isShutdownException(ackFailure))
        {
            // GH-6049. The dead letter is in storage, but the channel closed before the ack, so RabbitMQ requeues it
            // and it is recovered again later
            _logger.LogDebug(ackFailure,
                "The dead letter queue listener's channel closed before a recovered dead letter could be acknowledged. Rabbit MQ requeues it.");
        }
    }

    private async Task processDeadLetterAsync(BasicDeliverEventArgs args, CancellationToken ct)
    {
        var envelope = new Envelope
        {
            Data = args.Body.ToArray(),
            ContentType = args.BasicProperties.ContentType ?? EnvelopeConstants.JsonContentType,
        };

        // Map standard RabbitMQ properties to Wolverine envelope
        if (Guid.TryParse(args.BasicProperties.MessageId, out var messageId))
        {
            envelope.Id = messageId;
        }
        else
        {
            envelope.Id = Guid.NewGuid();
        }

        envelope.MessageType = args.BasicProperties.Type;
        envelope.CorrelationId = args.BasicProperties.CorrelationId;

        // GH-6072. A dead letter drained from a tenant's virtual host belongs to that tenant
        if (_tenantId != null)
        {
            envelope.TenantId = _tenantId;
        }

        // Copy all headers from the message
        if (args.BasicProperties.Headers != null)
        {
            foreach (var header in args.BasicProperties.Headers)
            {
                var value = header.Value switch
                {
                    byte[] b => Encoding.UTF8.GetString(b),
                    _ => header.Value?.ToString()
                };

                if (value != null)
                {
                    envelope.Headers[header.Key] = value;
                }
            }
        }

        // Extract exception info from Wolverine headers (InteropFriendly mode stamps these)
        var exceptionType = extractHeader(args.BasicProperties.Headers,
            DeadLetterQueueConstants.ExceptionTypeHeader) ?? "Unknown";
        var exceptionMessage = extractHeader(args.BasicProperties.Headers,
            DeadLetterQueueConstants.ExceptionMessageHeader) ?? "Recovered from RabbitMQ dead letter queue";

        // Extract x-death metadata from RabbitMQ (added by the DLX mechanism)
        var (originalQueue, deathReason, deathCount) = extractXDeathInfo(args.BasicProperties.Headers);

        if (string.IsNullOrEmpty(exceptionMessage) || exceptionMessage == "Recovered from RabbitMQ dead letter queue")
        {
            // Build a descriptive message from RabbitMQ's x-death metadata
            var parts = new List<string> { "Message dead-lettered by RabbitMQ" };
            if (!string.IsNullOrEmpty(originalQueue)) parts.Add($"from queue '{originalQueue}'");
            if (!string.IsNullOrEmpty(deathReason)) parts.Add($"reason: {deathReason}");
            if (deathCount > 0) parts.Add($"death count: {deathCount}");
            exceptionMessage = string.Join(", ", parts);
        }

        // Reconstruct source and destination info
        if (!string.IsNullOrEmpty(originalQueue))
        {
            envelope.Source = $"{_transport.Protocol}://queue/{originalQueue}";
            envelope.Destination = new Uri($"{_transport.Protocol}://queue/{originalQueue}");
        }
        else
        {
            // Fallback — use the DLQ queue name itself
            envelope.Destination = new Uri($"{_transport.Protocol}://queue/{args.Exchange ?? "unknown"}");
        }

        // Ensure SentAt is set (needed for dead letter storage)
        if (envelope.SentAt == default)
        {
            envelope.SentAt = _runtime.DurabilitySettings.Clock.GetUtcNow();
        }

        // Create a synthetic exception to pass to the dead letter storage
        var exception = new DeadLetterRecoveredException(exceptionType, exceptionMessage);

        // Write to the message store's dead letter storage
        await _runtime.Storage.Inbox.MoveToDeadLetterStorageAsync(envelope, exception);

        _logger.LogInformation(
            "Recovered dead letter {MessageId} (type={MessageType}) from RabbitMQ DLQ of broker '{Broker}' to database storage. " +
            "Original queue: {OriginalQueue}, Reason: {Reason}",
            envelope.Id, envelope.MessageType ?? "unknown", _brokerDescription, originalQueue ?? "unknown",
            deathReason ?? "unknown");
    }

    private static string? extractHeader(IDictionary<string, object?>? headers, string key)
    {
        if (headers == null) return null;
        if (!headers.TryGetValue(key, out var raw)) return null;
        return raw switch
        {
            byte[] b => Encoding.UTF8.GetString(b),
            _ => raw?.ToString()
        };
    }

    private static (string? originalQueue, string? reason, long count) extractXDeathInfo(
        IDictionary<string, object?>? headers)
    {
        if (headers == null) return (null, null, 0);
        if (!headers.TryGetValue("x-death", out var xDeathRaw)) return (null, null, 0);

        // x-death is a list of dictionaries added by RabbitMQ when a message is dead-lettered
        if (xDeathRaw is not IList<object> xDeathList || xDeathList.Count == 0)
            return (null, null, 0);

        // Take the first (most recent) death record
        if (xDeathList[0] is not IDictionary<string, object> firstDeath)
            return (null, null, 0);

        string? queue = null;
        string? reason = null;
        long count = 0;

        if (firstDeath.TryGetValue("queue", out var q))
            queue = q switch { byte[] b => Encoding.UTF8.GetString(b), _ => q?.ToString() };

        if (firstDeath.TryGetValue("reason", out var r))
            reason = r switch { byte[] b => Encoding.UTF8.GetString(b), _ => r?.ToString() };

        if (firstDeath.TryGetValue("count", out var c) && c is long l)
            count = l;

        return (queue, reason, count);
    }

    /// <summary>
    /// Closes every channel and the connection. Idempotent, safe to call concurrently, and never throws (GH-5314)
    /// </summary>
    public async Task CloseAsync(CancellationToken cancellationToken)
    {
        _closed = true;

        // Each channel and the connection are claimed before any await, so a concurrent caller finds nothing left
        // to close and can never close the connection underneath a channel close that is still in flight
        var channels = new List<IChannel>();
        foreach (var queueName in _channels.Keys.ToArray())
        {
            if (_channels.TryRemove(queueName, out var channel)) channels.Add(channel);
        }

        await Task.WhenAll(channels.Select(x => closeChannelAsync(x, cancellationToken)));

        await closeConnectionAsync(cancellationToken);
    }

    private async Task closeChannelAsync(IChannel channel, CancellationToken cancellationToken)
    {
        try
        {
            if (channel.IsOpen)
            {
                await channel.CloseAsync(cancellationToken);
            }
        }
        catch (Exception e)
        {
            logCloseFailure(e, "channel");
        }

        disposeQuietly(channel, "channel");
    }

    private async Task closeConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = Interlocked.Exchange(ref _connection, null);
        if (connection is null) return;

        try
        {
            if (connection.IsOpen)
            {
                await connection.CloseAsync(cancellationToken);
            }
        }
        catch (Exception e)
        {
            logCloseFailure(e, "connection");
        }

        disposeQuietly(connection, "connection");
    }

    private void disposeQuietly(IDisposable disposable, string what)
    {
        try
        {
            disposable.Dispose();
        }
        catch (Exception e)
        {
            logCloseFailure(e, what);
        }
    }

    private void logCloseFailure(Exception e, string what)
    {
        if (isShutdownException(e))
        {
            // Already closed by the broker, by the connection, or by another stop: nothing left to do
            _logger.LogDebug(e, "The RabbitMQ dead letter queue listener's {What} was already closed while stopping", what);
        }
        else
        {
            _logger.LogWarning(e, "Error closing the RabbitMQ dead letter queue listener's {What} while stopping", what);
        }
    }

    private static bool isShutdownException(Exception e)
    {
        // AlreadyClosedException is an OperationInterruptedException
        return e is OperationInterruptedException or ObjectDisposedException or OperationCanceledException;
    }
}
