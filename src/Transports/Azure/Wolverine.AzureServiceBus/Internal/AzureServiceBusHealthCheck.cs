using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wolverine.Configuration;
using Wolverine.Transports;

namespace Wolverine.AzureServiceBus.Internal;

internal class AzureServiceBusHealthCheck : WolverineTransportHealthCheck
{
    private readonly AzureServiceBusTransport _transport;
    private readonly ILogger _logger;
    private readonly TimeProvider _clock;

    // GH-6821. Each result is stamped on the application's clock
    public AzureServiceBusHealthCheck(AzureServiceBusTransport transport, ILogger<AzureServiceBusHealthCheck>? logger = null, TimeProvider? clock = null)
    {
        _transport = transport;
        _logger = logger ?? NullLogger<AzureServiceBusHealthCheck>.Instance;
        _clock = clock ?? TimeProvider.System;
    }

    public override string TransportName => "Azure Service Bus";

    // GH-6445. A named broker's transport has its own scheme, which is what its endpoint URIs carry
    public override string Protocol => _transport.Protocol;

    /// <summary>
    /// GH-6801. Probes the entities this application actually uses, through the data plane, so a least-privilege
    /// identity with only Listen and Send rights reads as healthy. The old probe, <c>GetNamespacePropertiesAsync</c>,
    /// needs Manage rights, so such an identity read as permanently Unhealthy while it worked fine. And it could not see
    /// a response or retry queue that was never created, which is what happens with the system queues on (the default)
    /// and an identity without the Manage rights to create them.
    /// <list type="bullet">
    ///   <item><description>Each system queue (response, retry), and the first application queue or subscription this
    ///   node listens to, is peeked: <c>PeekMessage</c> needs only Listen, opens a receive link that proves the entity
    ///   exists and is readable, and neither locks nor consumes anything.</description></item>
    ///   <item><description>With no listener to peek (or only session-enabled ones, which a plain receiver cannot open),
    ///   the first queue or topic is probed with <c>CreateMessageBatch</c> on a sender, which needs only Send and opens
    ///   a send link without sending anything.</description></item>
    ///   <item><description>With no entity at all, the namespace properties are read as before.</description></item>
    /// </list>
    /// A missing or refused entity reports Degraded and names it. Not reaching the namespace at all reports Unhealthy.
    /// </summary>
    public override async Task<TransportHealthResult> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        var data = new Dictionary<string, object>();
        var targets = PlanProbes(_transport);

        if (targets.Count == 0)
        {
            return await checkNamespaceAsync(data, cancellationToken);
        }

        var problems = new List<string>();
        foreach (var target in targets)
        {
            var outcome = await probeAsync(target, cancellationToken);
            data[target.Description] = outcome.ToString();

            switch (outcome)
            {
                case ProbeOutcome.Ok:
                    break;

                case ProbeOutcome.Missing:
                    problems.Add(target.IsSystem
                        ? $"system queue {target.EntityPath} does not exist. With the system queues enabled (the default), Wolverine creates it only under AutoProvision() with Manage rights: create it, grant Manage, or turn the system queues off with SystemQueuesAreEnabled(false)"
                        : $"{target.Description} does not exist");
                    break;

                case ProbeOutcome.Refused:
                    problems.Add(target.IsSystem
                        ? $"system queue {target.EntityPath} refused this identity's Listen rights: grant them, or turn the system queues off with SystemQueuesAreEnabled(false)"
                        : $"{target.Description} refused this identity's {(target.Listen ? "Listen" : "Send")} rights");
                    break;

                case ProbeOutcome.Unreachable:
                    return new TransportHealthResult(TransportName, Protocol, TransportHealthStatus.Unhealthy,
                        $"Azure Service Bus connectivity check failed on {target.Description}: {_lastFailure?.Message}",
                        _clock.GetUtcNow(), data);
            }
        }

        return problems.Count == 0
            ? new TransportHealthResult(TransportName, Protocol, TransportHealthStatus.Healthy, null,
                _clock.GetUtcNow(), data)
            : new TransportHealthResult(TransportName, Protocol, TransportHealthStatus.Degraded,
                string.Join("; ", problems), _clock.GetUtcNow(), data);
    }

    private Exception? _lastFailure;

    private async Task<TransportHealthResult> checkNamespaceAsync(Dictionary<string, object> data,
        CancellationToken cancellationToken)
    {
        try
        {
            var nsProperties = await _transport.ManagementClient.GetNamespacePropertiesAsync(cancellationToken);
            data["Namespace"] = nsProperties?.Value?.Name ?? "unknown";

            return new TransportHealthResult(TransportName, Protocol, TransportHealthStatus.Healthy, null,
                _clock.GetUtcNow(), data);
        }
        catch (UnauthorizedAccessException)
        {
            // No entity to probe, and reading the namespace needs Manage rights. Reaching the namespace and being
            // refused still says it is up
            return new TransportHealthResult(TransportName, Protocol, TransportHealthStatus.Degraded,
                "Azure Service Bus has no queue, topic or subscription configured to probe, and reading the namespace properties needs Manage rights this identity does not have",
                _clock.GetUtcNow(), data);
        }
        catch (Exception ex)
        {
            return new TransportHealthResult(TransportName, Protocol, TransportHealthStatus.Unhealthy,
                $"Azure Service Bus connectivity check failed: {ex.Message}", _clock.GetUtcNow(), data);
        }
    }

    internal enum ProbeOutcome
    {
        Ok,
        Missing,
        Refused,
        Unreachable
    }

    /// <summary>
    /// One entity to probe: <see cref="Listen"/> peeks it, otherwise a sender opens a send link to it
    /// </summary>
    internal record ProbeTarget(string Description, string EntityPath, string? SubscriptionName, bool Listen, bool IsSystem);

    /// <summary>
    /// Test seam for the data-plane probe of one entity. Throws what the Service Bus client throws
    /// </summary>
    internal Func<ProbeTarget, CancellationToken, Task>? ProbeOverride { get; set; }

    private async Task<ProbeOutcome> probeAsync(ProbeTarget target, CancellationToken cancellationToken)
    {
        try
        {
            if (ProbeOverride != null)
            {
                await ProbeOverride(target, cancellationToken);
            }
            else if (target.Listen)
            {
                var client = _transport.BusClient;
                await using var receiver = target.SubscriptionName == null
                    ? client.CreateReceiver(target.EntityPath)
                    : client.CreateReceiver(target.EntityPath, target.SubscriptionName);

                await receiver.PeekMessageAsync(cancellationToken: cancellationToken);
            }
            else
            {
                await using var sender = _transport.BusClient.CreateSender(target.EntityPath);
                using var batch = await sender.CreateMessageBatchAsync(cancellationToken);
            }

            return ProbeOutcome.Ok;
        }
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            var outcome = Classify(e);
            if (outcome == ProbeOutcome.Unreachable)
            {
                _lastFailure = e;
                _logger.LogWarning(e, "Azure Service Bus health probe of {Entity} failed", target.Description);
            }

            return outcome;
        }
    }

    internal static ProbeOutcome Classify(Exception e)
    {
        return e switch
        {
            UnauthorizedAccessException => ProbeOutcome.Refused,
            ServiceBusException { Reason: ServiceBusFailureReason.MessagingEntityNotFound } => ProbeOutcome.Missing,
            _ => ProbeOutcome.Unreachable
        };
    }

    /// <summary>
    /// The system queues, then one application entity: a listened queue or subscription that is not session
    /// enabled to peek, or else a queue or topic to open a send link to
    /// </summary>
    internal static IReadOnlyList<ProbeTarget> PlanProbes(AzureServiceBusTransport transport)
    {
        var targets = new List<ProbeTarget>();
        var queues = transport.Queues.ToArray();

        foreach (var queue in queues.Where(x => x.Role == EndpointRole.System && x.IsListener))
        {
            targets.Add(new ProbeTarget($"queue {queue.QueueName}", queue.QueueName, null, true, true));
        }

        var applicationQueues = queues.Where(x => x.Role == EndpointRole.Application).ToArray();

        var listenedQueue = applicationQueues.FirstOrDefault(x => x.IsListener && !x.RequiresSessions);
        if (listenedQueue != null)
        {
            targets.Add(new ProbeTarget($"queue {listenedQueue.QueueName}", listenedQueue.QueueName, null, true, false));
            return targets;
        }

        var subscription = transport.Subscriptions.FirstOrDefault(x => x.IsListener && !x.RequiresSessions);
        if (subscription != null)
        {
            targets.Add(new ProbeTarget($"subscription {subscription.Topic.TopicName}/{subscription.SubscriptionName}",
                subscription.Topic.TopicName, subscription.SubscriptionName, true, false));
            return targets;
        }

        var sendingQueue = applicationQueues.FirstOrDefault();
        if (sendingQueue != null)
        {
            targets.Add(new ProbeTarget($"queue {sendingQueue.QueueName}", sendingQueue.QueueName, null, false, false));
            return targets;
        }

        var topic = transport.Topics.FirstOrDefault(x => x.Role == EndpointRole.Application);
        if (topic != null)
        {
            targets.Add(new ProbeTarget($"topic {topic.TopicName}", topic.TopicName, null, false, false));
        }

        return targets;
    }

    public override async Task<long?> GetBrokerQueueDepthAsync(Uri endpointUri,
        CancellationToken cancellationToken = default)
    {
        // GH-6445. This transport's own scheme, so an endpoint on a named broker is answered by that broker's health check
        if (!endpointUri.Scheme.Equals(_transport.Protocol, StringComparison.OrdinalIgnoreCase)) return null;

        // Only a queue has a depth to read. Topics and subscriptions are asb://topic/...
        if (!endpointUri.Host.Equals("queue", StringComparison.OrdinalIgnoreCase)) return null;

        var queueName = endpointUri.Segments.LastOrDefault()?.TrimEnd('/');
        if (string.IsNullOrEmpty(queueName)) return null;
        queueName = Uri.UnescapeDataString(queueName);

        try
        {
            var managementClient = _transport.ManagementClient;
            var runtimeProps = await managementClient.GetQueueRuntimePropertiesAsync(queueName, cancellationToken);
            return runtimeProps.Value.ActiveMessageCount;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e, "Unable to read the broker queue depth for {Uri} from Azure Service Bus", endpointUri);
            return null;
        }
    }
}
