using Amazon.SQS.Model;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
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
/// GH-6066. Drains the dead letter queues of ONE Amazon SQS broker over that broker's own client. Queue names
/// are always resolved on that broker's transport, and each queue is drained by its own loop that retries with
/// a backoff, so one failing queue never stops the others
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
    /// Consumes every dead letter queue of this broker until <paramref name="stoppingToken"/> is cancelled.
    /// Never throws
    /// </summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            // The transport's SQS client is created when Wolverine connects the transport during
            // startup. Wait for it rather than building a second client so we share configuration,
            // credentials, and (for LocalStack) the service URL.
            await waitForClientAsync(stoppingToken);

            var queueNames = ResolveQueueNames();
            if (queueNames.Count == 0)
            {
                _logger.LogInformation(
                    "Amazon SQS dead letter queue recovery was enabled on broker '{Broker}', but no dead letter queues could be resolved. No recovery listeners were started.",
                    _transport.Protocol);
                return;
            }

            var tasks = queueNames.Select(name => drainQueueLoopAsync(name, stoppingToken)).ToArray();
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

    private async Task waitForClientAsync(CancellationToken token)
    {
        while (_transport.Client == null)
        {
            token.ThrowIfCancellationRequested();
            await Task.Delay(250.Milliseconds(), token);
        }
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

    private async Task drainQueueLoopAsync(string queueName, CancellationToken stoppingToken)
    {
        // Always this broker's queue, never a queue of the same name on another broker
        var queue = _transport.Queues[queueName];
        var failedCount = 0;

        _logger.LogInformation(
            "Started Amazon SQS dead letter queue recovery listener on queue '{QueueName}' of broker '{Broker}'. Messages will be recovered to durable storage.",
            queueName, _transport.Protocol);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (queue.QueueUrl.IsEmpty())
                {
                    await queue.InitializeAsync(_logger);
                }

                var request = new ReceiveMessageRequest(queue.QueueUrl)
                {
                    MaxNumberOfMessages = 10,
                    WaitTimeSeconds = 5,
                    VisibilityTimeout = 60,
                    MessageAttributeNames = ["All"]
                };

                var results = await _transport.Client!.ReceiveMessageAsync(request, stoppingToken);

                failedCount = 0;

                if (results.Messages == null || results.Messages.Count == 0)
                {
                    await Task.Delay(250.Milliseconds(), stoppingToken);
                    continue;
                }

                foreach (var message in results.Messages)
                {
                    await recoverMessageAsync(queue, message, stoppingToken);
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
                    "Error while recovering dead letters from Amazon SQS queue '{QueueName}' of broker '{Broker}'. Retrying in {Delay}.",
                    queueName, _transport.Protocol, pause);
                await Task.Delay(pause, stoppingToken);
            }
        }
    }

    private async Task recoverMessageAsync(AmazonSqsQueue queue, Message message, CancellationToken token)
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

            envelope.Destination ??= queue.Uri;
            envelope.Source ??= queue.Uri.ToString();
            if (envelope.SentAt == default)
            {
                envelope.SentAt = DateTimeOffset.UtcNow;
            }

            var exception = new DeadLetterRecoveredException(exceptionType, exceptionMessage);
            await _runtime.Storage.Inbox.MoveToDeadLetterStorageAsync(envelope, exception);

            // Only delete once the dead letter has been safely persisted.
            await _transport.Client!.DeleteMessageAsync(queue.QueueUrl, message.ReceiptHandle, token);

            _logger.LogInformation(
                "Recovered dead letter {MessageId} (type={MessageType}) from Amazon SQS queue '{QueueName}' to durable storage.",
                envelope.Id, envelope.MessageType ?? "unknown", queue.QueueName);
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
