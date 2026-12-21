using Amazon.SQS.Model;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.AmazonSqs.Internal;

/// <summary>
/// Dead letter queue recovery settings for one Amazon SQS broker: which of its dead letter queues are drained.
/// Each broker has its own on <see cref="AmazonSqsTransport.DeadLetterQueueRecovery"/> (GH-6066). When no
/// queue names are supplied, the listener recovers from every distinct dead-letter queue used by a listening
/// SQS queue of that broker.
/// </summary>
public class AmazonSqsDeadLetterQueueRecoverySettings
{
    /// <summary>
    /// The dead letter queues on this broker to drain. When empty, the dead letter queue of every listening
    /// queue on this broker is drained
    /// </summary>
    public List<string> QueueNames { get; } = new();

    /// <summary>
    /// Does the recovery listener drain the dead letter queue of this listening queue? The single rule
    /// shared by the listener when it picks its queues and by <see cref="AmazonSqsQueue"/> when it
    /// reports <see cref="Wolverine.Configuration.DeadLetterStorageMode.NativeWithRecovery"/> (GH-5313):
    /// with no <see cref="QueueNames"/> the dead letter queue of every listening queue is drained,
    /// otherwise only the named dead letter queues.
    /// </summary>
    internal bool Drains(AmazonSqsQueue listeningQueue)
    {
        var deadLetterQueueName = listeningQueue.DeadLetterQueueName;
        if (deadLetterQueueName.IsEmpty()) return false;

        if (QueueNames.Count == 0) return listeningQueue.IsListener;

        var sanitized = AmazonSqsTransport.SanitizeSqsName(deadLetterQueueName!);
        return QueueNames.Any(x => AmazonSqsTransport.SanitizeSqsName(x) == sanitized);
    }
}

/// <summary>
/// Marks the dead letter queue recovery services as registered, once for the whole application
/// </summary>
internal class SqsDeadLetterQueueRecoveryRegistration;

/// <summary>
/// Background service that drains one or more Amazon SQS dead letter queues and recovers the
/// messages into Wolverine's durable dead letter storage (the <c>wolverine_dead_letters</c> table).
/// This bridges SQS's native dead-lettering with Wolverine's database-backed dead letter management,
/// so natively dead-lettered messages become queryable and replayable through <see cref="Wolverine.Persistence.Durability.IDeadLetters"/>
/// and tools like CritterWatch. This mirrors the RabbitMQ <c>EnableDeadLetterQueueRecovery()</c> feature.
/// It runs an independent consumer, over that broker's own SQS client, for every Amazon SQS broker that
/// enables recovery, so one broker's failures never stop another's recovery (GH-6066)
/// </summary>
public class SqsDeadLetterQueueListener : BackgroundService
{
    private readonly ILogger<SqsDeadLetterQueueListener> _logger;
    private readonly Lazy<SqsDeadLetterQueueRecoveryConsumer[]> _consumers;

    /// <summary>
    /// Recovers dead letters for every Amazon SQS broker in the application that enables dead letter queue
    /// recovery, each with its own <see cref="AmazonSqsTransport.DeadLetterQueueRecovery"/> settings
    /// </summary>
    public SqsDeadLetterQueueListener(IWolverineRuntime runtime, ILogger<SqsDeadLetterQueueListener> logger)
    {
        _logger = logger;
        _consumers = new Lazy<SqsDeadLetterQueueRecoveryConsumer[]>(() => runtime.Options.Transports
            .OfType<AmazonSqsTransport>()
            .Where(x => x.DeadLetterQueueRecovery != null)
            .Select(x => new SqsDeadLetterQueueRecoveryConsumer(x, x.DeadLetterQueueRecovery!, runtime, logger))
            .ToArray());
    }

    /// <summary>
    /// Recovers dead letters from the queues in <paramref name="settings"/> on <paramref name="transport"/> only
    /// </summary>
    public SqsDeadLetterQueueListener(AmazonSqsTransport transport, IWolverineRuntime runtime,
        AmazonSqsDeadLetterQueueRecoverySettings settings, ILogger<SqsDeadLetterQueueListener> logger)
    {
        _logger = logger;
        var consumer = new SqsDeadLetterQueueRecoveryConsumer(transport, settings, runtime, logger);
        _consumers = new Lazy<SqsDeadLetterQueueRecoveryConsumer[]>(() => [consumer]);
    }

    internal IReadOnlyList<SqsDeadLetterQueueRecoveryConsumer> Consumers => _consumers.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consumers = _consumers.Value;
        if (consumers.Length == 0)
        {
            _logger.LogDebug("No Amazon SQS broker enables dead letter queue recovery");
            return;
        }

        // Each consumer isolates its own failures and never throws out of here
        await Task.WhenAll(consumers.Select(x => x.RunAsync(stoppingToken)));
    }
}

/// <summary>
/// GH-6073. One dead letter queue that a <see cref="SqsDeadLetterQueueRecoveryConsumer"/> drains: the queue's name,
/// the transport whose client and queue cache it is read through (the broker's own, or a tenant's child transport
/// for its own account or region), and the tenant it belongs to, if any
/// </summary>
internal sealed record SqsDeadLetterRecoverySource(AmazonSqsTransport Owner, string QueueName, string? TenantId);

/// <summary>
/// GH-6066. Drains the dead letter queues of ONE Amazon SQS broker over that broker's own client. Queue names
/// are always resolved on that broker's transport, and each queue is drained by its own loop that retries with
/// a backoff, so one failing queue never stops the others.
/// GH-6073: the dead letter queues of the broker's tenant-aware queues are drained on every tenant's own account
/// or region as well (<c>AddTenant()</c>), each over that tenant's own client with its own loop, and the recovered
/// dead letters carry the tenant id
/// </summary>
internal sealed class SqsDeadLetterQueueRecoveryConsumer
{
    private readonly AmazonSqsTransport _transport;
    private readonly IWolverineRuntime _runtime;
    private readonly AmazonSqsDeadLetterQueueRecoverySettings _settings;
    private readonly ILogger _logger;

    public SqsDeadLetterQueueRecoveryConsumer(AmazonSqsTransport transport,
        AmazonSqsDeadLetterQueueRecoverySettings settings, IWolverineRuntime runtime, ILogger logger)
    {
        _transport = transport;
        _runtime = runtime;
        _settings = settings;
        _logger = logger;
    }

    public AmazonSqsTransport Transport => _transport;

    /// <summary>
    /// Consumes every dead letter queue of this broker, and of its tenants, until <paramref name="stoppingToken"/>
    /// is cancelled. Never throws
    /// </summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            // The transport's SQS client is created when Wolverine connects the transport during
            // startup. Wait for it rather than building a second client so we share configuration,
            // credentials, and (for LocalStack) the service URL.
            await waitForClientAsync(_transport, stoppingToken);

            var sources = ResolveSources();
            if (sources.Count == 0)
            {
                _logger.LogInformation(
                    "Amazon SQS dead letter queue recovery was enabled on broker '{Broker}', but no dead letter queues could be resolved. No recovery listeners were started.",
                    _transport.Protocol);
                return;
            }

            var tasks = sources.Select(source => drainQueueLoopAsync(source, stoppingToken)).ToArray();
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Amazon SQS dead letter queue recovery listener failed for broker '{Broker}'",
                _transport.Protocol);
        }
    }

    private static async Task waitForClientAsync(AmazonSqsTransport transport, CancellationToken token)
    {
        while (transport.Client == null)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(250.Milliseconds(), token);
        }
    }

    /// <summary>
    /// Every dead letter queue this consumer drains: the broker's own, then each tenant's
    /// </summary>
    internal IReadOnlyList<SqsDeadLetterRecoverySource> ResolveSources()
    {
        return ResolveQueueNames()
            .Select(name => new SqsDeadLetterRecoverySource(_transport, name, null))
            .Concat(ResolveTenantSources())
            .ToList();
    }

    internal IReadOnlyList<string> ResolveQueueNames()
    {
        if (_settings.QueueNames.Count > 0)
        {
            return _settings.QueueNames.Select(AmazonSqsTransport.SanitizeSqsName).Distinct().ToList();
        }

        return _transport.Queues
            .Where(x => _settings.Drains(x))
            .Select(x => x.DeadLetterQueueName)
            .Where(x => x.IsNotEmpty())
            .Distinct()
            .Select(x => x!)
            .ToList();
    }

    /// <summary>
    /// GH-6073. The dead letter queues on each tenant's own account or region. Only a tenant-aware queue of this
    /// broker that recovery drains listens per tenant, so only its dead letter queue is drained per tenant, under
    /// the name the queue's tenant twin redrives to. A queue that is not tenant aware stays on the broker alone
    /// </summary>
    internal IReadOnlyList<SqsDeadLetterRecoverySource> ResolveTenantSources()
    {
        if (!_transport.Tenants.Any()) return [];

        var queueNames = _transport.Queues
            .Where(x => x.TenancyBehavior == TenancyBehavior.TenantAware && _settings.Drains(x))
            .Select(x => x.TenantDeadLetterQueueName())
            .Where(x => x.IsNotEmpty())
            .Select(x => x!)
            .Distinct()
            .ToList();

        return _transport.Tenants
            .SelectMany(tenant => queueNames.Select(name =>
                new SqsDeadLetterRecoverySource(tenant.Transport, name, tenant.TenantId)))
            .ToList();
    }

    private async Task drainQueueLoopAsync(SqsDeadLetterRecoverySource source, CancellationToken stoppingToken)
    {
        // A tenant's client is built when the broker connects its tenants, after the broker's own client
        await waitForClientAsync(source.Owner, stoppingToken);

        // Always the owning transport's queue, never a queue of the same name on another broker or tenant
        var queue = source.Owner.Queues[source.QueueName];
        string? queueUrl = null;

        // The dead letter belongs to this broker, so a tenant's recovered dead letters name the broker's scheme
        // rather than the tenant's internal child transport's
        var queueUri = new Uri($"{_transport.Protocol}://{queue.QueueName}");
        var failedCount = 0;

        _logger.LogInformation(
            "Started Amazon SQS dead letter queue recovery listener on queue '{QueueName}' of broker '{Broker}' (tenant '{TenantId}'). Messages will be recovered to durable storage.",
            source.QueueName, _transport.Protocol, source.TenantId ?? "default");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                queueUrl ??= await resolveQueueUrlAsync(source, queue, stoppingToken);

                var request = new ReceiveMessageRequest(queueUrl)
                {
                    MaxNumberOfMessages = 10,
                    WaitTimeSeconds = 5,
                    VisibilityTimeout = 60,
                    MessageAttributeNames = ["All"]
                };

                var results = await source.Owner.Client!.ReceiveMessageAsync(request, stoppingToken);

                failedCount = 0;

                if (results.Messages == null || results.Messages.Count == 0)
                {
                    await Task.Delay(250.Milliseconds(), stoppingToken);
                    continue;
                }

                foreach (var message in results.Messages)
                {
                    await recoverMessageAsync(source, queue, queueUrl, queueUri, message, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception e)
            {
                failedCount++;
                var pause = failedCount > 5 ? 5.Seconds() : (failedCount * 200).Milliseconds();
                _logger.LogError(e,
                    "Error while recovering dead letters from Amazon SQS queue '{QueueName}' of broker '{Broker}' (tenant '{TenantId}'). Retrying in {Delay}.",
                    source.QueueName, _transport.Protocol, source.TenantId ?? "default", pause);
                await Task.Delay(pause, stoppingToken);
            }
        }
    }

    /// <summary>
    /// The broker's own dead letter queue is initialized (and provisioned) as before. A tenant's is only looked up:
    /// the broker provisions the tenant's queues on the tenant's account as it connects, and the tenant's listener
    /// shares this queue object, so recovery must not create it with attributes of its own. Until it exists the
    /// lookup fails and the drain loop retries with its backoff
    /// </summary>
    private async Task<string> resolveQueueUrlAsync(SqsDeadLetterRecoverySource source, AmazonSqsQueue queue,
        CancellationToken token)
    {
        if (source.TenantId == null)
        {
            if (queue.QueueUrl.IsEmpty())
            {
                await queue.InitializeAsync(_logger);
            }

            return queue.QueueUrl!;
        }

        if (queue.QueueUrl.IsNotEmpty()) return queue.QueueUrl!;

        var response = await source.Owner.Client!.GetQueueUrlAsync(source.QueueName, token);
        return response.QueueUrl;
    }

    private async Task recoverMessageAsync(SqsDeadLetterRecoverySource source, AmazonSqsQueue queue, string queueUrl,
        Uri queueUri, Message message, CancellationToken token)
    {
        try
        {
            var envelope = new Envelope();
            string exceptionType;
            string exceptionMessage;

            try
            {
                var mapper = queue.BuildMapper(_runtime);
                mapper.ReadEnvelopeData(envelope, message.Body, message.MessageAttributes ?? new Dictionary<string, MessageAttributeValue>());

                // Wolverine stamps these onto the envelope headers when it moves a failed message to
                // the dead letter queue (see DeadLetterQueueConstants.StampFailureMetadata).
                exceptionType = headerOrDefault(envelope, DeadLetterQueueConstants.ExceptionTypeHeader, "Unknown");
                exceptionMessage = headerOrDefault(envelope, DeadLetterQueueConstants.ExceptionMessageHeader,
                    "Recovered from Amazon SQS dead letter queue");
            }
            catch (Exception readError)
            {
                // The dead letter body wasn't a Wolverine envelope (for example, a message moved by a
                // native SQS redrive policy from a non-Wolverine producer). Preserve it with a minimal
                // envelope so it is still visible and not silently lost.
                _logger.LogWarning(readError,
                    "Could not reconstruct a Wolverine envelope from SQS dead letter message {MessageId} on '{QueueName}'. Persisting a minimal envelope.",
                    message.MessageId, queue.QueueName);

                envelope = new Envelope
                {
                    Data = System.Text.Encoding.UTF8.GetBytes(message.Body ?? string.Empty),
                    ContentType = EnvelopeConstants.JsonContentType,
                    MessageType = "unknown"
                };
                exceptionType = "Unknown";
                exceptionMessage = "Recovered from Amazon SQS dead letter queue (non-Wolverine message)";
            }

            if (envelope.Id == Guid.Empty)
            {
                envelope.Id = Guid.NewGuid();
            }

            // GH-6073: a dead letter read from a tenant's own account or region belongs to that tenant, the same
            // as the tenant's listener stamps every message it receives (TenantIdRule)
            if (source.TenantId != null)
            {
                envelope.TenantId = source.TenantId;
            }

            envelope.Destination ??= queueUri;
            envelope.Source ??= queueUri.ToString();
            if (envelope.SentAt == default)
            {
                envelope.SentAt = _runtime.DurabilitySettings.Clock.GetUtcNow();
            }

            var exception = new DeadLetterRecoveredException(exceptionType, exceptionMessage);
            await _runtime.Storage.Inbox.MoveToDeadLetterStorageAsync(envelope, exception);

            // Only delete once the dead letter has been safely persisted.
            await source.Owner.Client!.DeleteMessageAsync(queueUrl, message.ReceiptHandle, token);

            _logger.LogInformation(
                "Recovered dead letter {MessageId} (type={MessageType}) from Amazon SQS queue '{QueueName}' (tenant '{TenantId}') to durable storage.",
                envelope.Id, envelope.MessageType ?? "unknown", queue.QueueName, source.TenantId ?? "default");
        }
        catch (Exception e)
        {
            // Leave the message on the queue (its visibility timeout returns it) so a transient
            // storage failure doesn't lose the dead letter.
            _logger.LogError(e,
                "Failed to recover SQS dead letter message {MessageId} from '{QueueName}'", message.MessageId,
                queue.QueueName);
        }
    }

    private static string headerOrDefault(Envelope envelope, string key, string fallback)
    {
        return envelope.Headers.TryGetValue(key, out var value) && value.IsNotEmpty() ? value! : fallback;
    }
}
