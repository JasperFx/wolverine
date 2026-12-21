using Azure.Messaging.ServiceBus;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.AzureServiceBus.Internal;

/// <summary>
/// GH-6063. Recovers the dead letters of ONE Azure Service Bus broker, over that broker's own client and with
/// that broker's own <see cref="AzureServiceBusDeadLetterQueueRecoverySettings"/>. Each dead letter source is
/// drained on its own loop, so a source that fails is retried with a backoff and never stops the others
/// </summary>
internal sealed class AzureServiceBusDeadLetterRecoveryConsumer
{
    private readonly AzureServiceBusTransport _transport;
    private readonly IWolverineRuntime _runtime;
    private readonly AzureServiceBusDeadLetterQueueRecoverySettings _settings;
    private readonly ILogger _logger;

    public AzureServiceBusDeadLetterRecoveryConsumer(AzureServiceBusTransport transport,
        AzureServiceBusDeadLetterQueueRecoverySettings settings, IWolverineRuntime runtime, ILogger logger)
    {
        _transport = transport;
        _runtime = runtime;
        _settings = settings;
        _logger = logger;
    }

    public AzureServiceBusTransport Transport => _transport;

    public AzureServiceBusDeadLetterQueueRecoverySettings Settings => _settings;

    /// <summary>
    /// The names of the dead letter sources this consumer drains in the broker's own namespace
    /// </summary>
    internal IReadOnlyList<string> SourceNames() =>
        resolveSources().Where(x => x.TenantId == null).Select(x => x.Name).ToArray();

    /// <summary>
    /// Every dead letter source this consumer drains: the broker's own and, for each tenant added with
    /// AddTenantByConnectionString(), the tenant aware sources in that tenant's namespace (GH-6070)
    /// </summary>
    internal IReadOnlyList<DrainSource> Sources() => resolveSources();

    /// <summary>
    /// Describes one dead letter source to drain. A managed source is a normal Wolverine dead letter
    /// queue (full envelope, exception metadata in application properties); a sub-queue source is a
    /// native <c>$DeadLetterQueue</c> (exception metadata in DeadLetterReason/DeadLetterErrorDescription).
    /// <see cref="Transport"/> is the transport whose client reads the source: the broker itself, or a tenant's
    /// own transport for a source in that tenant's namespace, in which case <see cref="TenantId"/> is that tenant
    /// </summary>
    internal sealed record DrainSource(string Name, bool IsSubQueue, AzureServiceBusEndpoint? Endpoint,
        AzureServiceBusTransport Transport, string? TenantId, Func<ServiceBusClient, ServiceBusReceiver> CreateReceiverFrom)
    {
        public ServiceBusReceiver CreateReceiver() => CreateReceiverFrom(Transport.BusClient);

        public string Description => TenantId == null ? Name : $"{Name} (tenant '{TenantId}')";
    }

    /// <summary>
    /// Drains every dead letter source of this broker until <paramref name="stoppingToken"/> is cancelled. Never throws
    /// </summary>
    public async Task RunAsync(CancellationToken stoppingToken)
    {
        try
        {
            var sources = resolveSources();
            if (sources.Count == 0)
            {
                _logger.LogInformation(
                    "Azure Service Bus dead letter queue recovery was enabled on broker '{Broker}', but no dead letter sources were found. No recovery listeners were started.",
                    _transport.Protocol);
                return;
            }

            // One loop per source, tenant sources included, so one tenant namespace's outage never stops the others
            var tasks = sources.Select(source => drainLoopAsync(source, stoppingToken)).ToArray();
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Azure Service Bus dead letter queue recovery listener failed for broker '{Broker}'",
                _transport.Protocol);
        }
    }

    private List<DrainSource> resolveSources()
    {
        var listeningQueues = _transport.Queues.Where(x => x.IsListener).ToArray();
        var listeningSubscriptions = _transport.Subscriptions.Where(x => x.IsListener).ToArray();

        var sources = new List<DrainSource>();

        // Wolverine-managed dead letter queues — where buffered/durable endpoints move failures.
        // Resolve each managed dead letter queue as a real endpoint so the recovered envelope gets
        // a non-null Destination/Uri and that queue's own envelope mapper.
        var managedDlqs = listeningQueues
            .Select(x => x.DeadLetterQueueName)
            .Where(x => x.IsNotEmpty())
            .Distinct()
            .Select(x => _transport.Queues[x!])
            .ToArray();

        addSources(sources, _transport, null, managedDlqs, listeningQueues, listeningSubscriptions);

        // GH-6070. A tenant aware queue or subscription also listens in each tenant's namespace, over that tenant's
        // own transport (see BuildListenerForQueue / BuildListenerForSubscription), so its native dead letters sit
        // in that namespace. A buffered or durable one dead letters through a tenanted sender to the managed dead
        // letter queue in the tenant's namespace when that queue is itself tenant aware (BuildInlineSenderForQueue).
        // Global endpoints only ever live in the broker's own namespace.
        if (_transport.Tenants.Any())
        {
            var tenantDlqs = managedDlqs.Where(isTenantAware).ToArray();
            var tenantQueues = listeningQueues.Where(isTenantAware).ToArray();
            var tenantSubscriptions = listeningSubscriptions.Where(isTenantAware).ToArray();

            foreach (var tenant in _transport.Tenants)
            {
                // The same credential fallback the broker applies before it uses a tenant's client
                tenant.Transport.NamedKeyCredential ??= _transport.NamedKeyCredential;
                tenant.Transport.SasCredential ??= _transport.SasCredential;
                tenant.Transport.TokenCredential ??= _transport.TokenCredential;

                addSources(sources, tenant.Transport, tenant.TenantId, tenantDlqs, tenantQueues, tenantSubscriptions);
            }
        }

        return sources.Where(x => _settings.Drains(_transport, x.Name)).ToList();
    }

    private static bool isTenantAware(AzureServiceBusEndpoint endpoint) =>
        endpoint.TenancyBehavior == TenancyBehavior.TenantAware;

    private static void addSources(List<DrainSource> sources, AzureServiceBusTransport transport, string? tenantId,
        IEnumerable<AzureServiceBusQueue> managedDlqs, IEnumerable<AzureServiceBusQueue> listeningQueues,
        IEnumerable<AzureServiceBusSubscription> listeningSubscriptions)
    {
        foreach (var dlq in managedDlqs)
        {
            var dlqName = dlq.QueueName;
            sources.Add(new DrainSource(dlqName, false, dlq, transport, tenantId,
                client => client.CreateReceiver(dlqName)));
        }

        // Native $DeadLetterQueue sub-queues — inline endpoints and ASB-native dead letters.
        foreach (var queue in listeningQueues)
        {
            var queueName = queue.QueueName;
            sources.Add(new DrainSource(queueName, true, queue, transport, tenantId,
                client => client.CreateReceiver(queueName,
                    new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter })));
        }

        foreach (var subscription in listeningSubscriptions)
        {
            var topicName = subscription.Topic.TopicName;
            var subscriptionName = subscription.SubscriptionName;
            sources.Add(new DrainSource(subscriptionName, true, subscription, transport, tenantId,
                client => client.CreateReceiver(topicName, subscriptionName,
                    new ServiceBusReceiverOptions { SubQueue = SubQueue.DeadLetter })));
        }
    }

    private async Task drainLoopAsync(DrainSource source, CancellationToken stoppingToken)
    {
        var failedCount = 0;
        ServiceBusReceiver? receiver = null;
        IAzureServiceBusEnvelopeMapper? mapper = null;
        var mapperBuilt = false;

        _logger.LogInformation(
            "Started Azure Service Bus dead letter recovery listener on '{Source}' ({Kind}) of broker '{Broker}'. Messages will be recovered to durable storage.",
            source.Description, source.IsSubQueue ? "native sub-queue" : "managed queue", _transport.Protocol);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (!mapperBuilt)
                    {
                        // The managed dead letter queue holds full Wolverine envelopes; use a real endpoint's mapper
                        // when we have one, otherwise fall back to the default mapper. Built inside the retry loop so
                        // a failure here is retried rather than stopping this source for good (GH-6063)
                        mapper = (source.Endpoint ?? _transport.Queues.FirstOrDefault(x => x.IsListener))
                            ?.BuildMapper(_runtime);
                        mapperBuilt = true;
                    }

                    receiver ??= source.CreateReceiver();

                    var messages = await receiver.ReceiveMessagesAsync(20, 5.Seconds(), stoppingToken);

                    failedCount = 0;

                    if (messages == null || messages.Count == 0)
                    {
                        continue;
                    }

                    foreach (var message in messages)
                    {
                        await recoverMessageAsync(source, mapper, receiver, message, stoppingToken);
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
                        "Error while recovering dead letters from Azure Service Bus source '{Source}' of broker '{Broker}'",
                        source.Description, _transport.Protocol);

                    // Rebuild the receiver on the next pass in case the connection went bad
                    if (receiver != null)
                    {
                        await disposeQuietlyAsync(receiver, source);
                        receiver = null;
                    }

                    await Task.Delay(pause, stoppingToken);
                }
            }
        }
        finally
        {
            if (receiver != null)
            {
                await disposeQuietlyAsync(receiver, source);
            }
        }
    }

    private async Task disposeQuietlyAsync(ServiceBusReceiver receiver, DrainSource source)
    {
        try
        {
            await receiver.DisposeAsync();
        }
        catch (Exception e)
        {
            _logger.LogDebug(e, "Error disposing the dead letter recovery receiver for '{Source}' of broker '{Broker}'",
                source.Description, _transport.Protocol);
        }
    }

    private async Task recoverMessageAsync(DrainSource source, IAzureServiceBusEnvelopeMapper? mapper,
        ServiceBusReceiver receiver, ServiceBusReceivedMessage message, CancellationToken token)
    {
        try
        {
            var envelope = new Envelope();

            try
            {
                if (mapper != null)
                {
                    mapper.MapIncomingToEnvelope(envelope, message);
                }
                else
                {
                    envelope.Data = message.Body.ToArray();
                    envelope.ContentType = message.ContentType ?? EnvelopeConstants.JsonContentType;
                    envelope.MessageType = message.Subject;
                }
            }
            catch (Exception readError)
            {
                _logger.LogWarning(readError,
                    "Could not reconstruct a Wolverine envelope from Azure Service Bus dead letter message {MessageId} on '{Source}'. Persisting a minimal envelope.",
                    message.MessageId, source.Description);

                envelope = new Envelope
                {
                    Data = message.Body.ToArray(),
                    ContentType = message.ContentType ?? EnvelopeConstants.JsonContentType,
                    MessageType = message.Subject ?? "unknown"
                };
            }

            if (envelope.Id == Guid.Empty)
            {
                envelope.Id = Guid.NewGuid();
            }

            // GH-6070: a dead letter read from a tenant's namespace belongs to that tenant, whatever the message said
            if (source.TenantId != null)
            {
                envelope.TenantId = source.TenantId;
            }

            envelope.Destination ??= source.Endpoint?.Uri;
            envelope.Source ??= source.Endpoint?.Uri.ToString() ?? source.Name;
            if (envelope.SentAt == default)
            {
                envelope.SentAt = _runtime.DurabilitySettings.Clock.GetUtcNow();
            }

            var (exceptionType, exceptionMessage) = resolveExceptionInfo(envelope, message);
            var exception = new DeadLetterRecoveredException(exceptionType, exceptionMessage);
            await _runtime.Storage.Inbox.MoveToDeadLetterStorageAsync(envelope, exception);

            // Only settle the dead letter once it is safely persisted.
            await receiver.CompleteMessageAsync(message, token);

            _logger.LogInformation(
                "Recovered dead letter {MessageId} (type={MessageType}) from Azure Service Bus '{Source}' to durable storage. Reason: {Reason}",
                envelope.Id, envelope.MessageType ?? "unknown", source.Description, exceptionType);
        }
        catch (Exception e)
        {
            // Leave the message in place (its lock expires and it returns) so a transient storage
            // failure doesn't lose the dead letter.
            _logger.LogError(e,
                "Failed to recover Azure Service Bus dead letter message {MessageId} from '{Source}'",
                message.MessageId, source.Description);
        }
    }

    private static (string exceptionType, string exceptionMessage) resolveExceptionInfo(Envelope envelope,
        ServiceBusReceivedMessage message)
    {
        // Wolverine stamps these onto the message (and thus the envelope headers) when it moves a
        // failed message to its managed dead letter queue.
        var type = headerOrNull(envelope, DeadLetterQueueConstants.ExceptionTypeHeader)
                   ?? (message.DeadLetterReason.IsNotEmpty() ? message.DeadLetterReason : null)
                   ?? "Unknown";

        var description = headerOrNull(envelope, DeadLetterQueueConstants.ExceptionMessageHeader)
                          ?? (message.DeadLetterErrorDescription.IsNotEmpty() ? message.DeadLetterErrorDescription : null)
                          ?? "Recovered from Azure Service Bus dead letter queue";

        return (type!, description!);
    }

    private static string? headerOrNull(Envelope envelope, string key)
    {
        return envelope.Headers.TryGetValue(key, out var value) && value.IsNotEmpty() ? value : null;
    }
}
