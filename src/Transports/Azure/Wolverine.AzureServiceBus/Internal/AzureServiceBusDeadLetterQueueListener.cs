using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;

namespace Wolverine.AzureServiceBus.Internal;

/// <summary>
/// Dead letter queue recovery settings for one Azure Service Bus broker: which of its dead letter sources
/// are drained. Each broker has its own on <see cref="AzureServiceBusTransport.DeadLetterQueueRecovery"/>
/// (GH-6063). When no names are supplied, the listener recovers from both the Wolverine-managed dead letter queue(s) and the native
/// <c>$DeadLetterQueue</c> sub-queue of every listening queue and subscription.
/// </summary>
public class AzureServiceBusDeadLetterQueueRecoverySettings
{
    /// <summary>
    /// Optional set of names to restrict recovery to. A name may be a Wolverine-managed dead letter
    /// queue name, a listening queue name, or a subscription endpoint name. When empty, every
    /// managed dead letter queue and every listening queue/subscription's native dead letter
    /// sub-queue is drained.
    /// </summary>
    public List<string> EndpointNames { get; } = new();

    /// <summary>
    /// Does the recovery listener drain the dead letter source with this name? The single rule shared
    /// by the listener when it picks its sources and by the endpoints when they report
    /// <see cref="Wolverine.Configuration.DeadLetterStorageMode.NativeWithRecovery"/> (GH-5313): with no
    /// <see cref="EndpointNames"/> every source is drained, otherwise only the named ones, compared after
    /// sanitizing both sides.
    /// </summary>
    internal bool Drains(AzureServiceBusTransport transport, string sourceName)
    {
        if (EndpointNames.Count == 0) return true;

        var sanitized = transport.SanitizeIdentifier(sourceName);
        return EndpointNames.Any(x => transport.SanitizeIdentifier(x) == sanitized);
    }
}

/// <summary>
/// Background service that recovers Azure Service Bus dead letters into Wolverine's durable dead
/// letter storage (the <c>wolverine_dead_letters</c> table), so natively dead-lettered messages
/// become queryable and replayable through <see cref="Wolverine.Persistence.Durability.IDeadLetters"/>
/// and tools like CritterWatch. It drains two kinds of source:
/// <list type="bullet">
///   <item>The Wolverine-managed dead letter queue(s) (default <c>wolverine-dead-letter-queue</c>),
///   where buffered and durable endpoints move failed messages with the exception metadata stamped
///   onto the message.</item>
///   <item>The native <c>$DeadLetterQueue</c> sub-queue of each listening queue and subscription,
///   where inline endpoints and Azure Service Bus itself (TTL / max-delivery) dead-letter messages,
///   reading the native <c>DeadLetterReason</c>/<c>DeadLetterErrorDescription</c>.</item>
/// </list>
/// This mirrors the RabbitMQ <c>EnableDeadLetterQueueRecovery()</c> feature. It runs an independent
/// recovery consumer, over that broker's own client, for every Azure Service Bus broker (the default one and
/// each named broker) that enables recovery, so one broker's failures never stop another's recovery (GH-6063)
/// </summary>
public class AzureServiceBusDeadLetterQueueListener : BackgroundService
{
    private readonly ILogger<AzureServiceBusDeadLetterQueueListener> _logger;
    private readonly Lazy<AzureServiceBusDeadLetterRecoveryConsumer[]> _consumers;

    /// <summary>
    /// Recovers dead letters for every Azure Service Bus broker in the application that enables dead letter
    /// queue recovery, each with its own <see cref="AzureServiceBusTransport.DeadLetterQueueRecovery"/> settings
    /// </summary>
    public AzureServiceBusDeadLetterQueueListener(IWolverineRuntime runtime,
        ILogger<AzureServiceBusDeadLetterQueueListener> logger)
    {
        _logger = logger;
        _consumers = new Lazy<AzureServiceBusDeadLetterRecoveryConsumer[]>(() => runtime.Options.Transports
            .OfType<AzureServiceBusTransport>()
            .Where(x => x.DeadLetterQueueRecovery != null)
            .Select(x => new AzureServiceBusDeadLetterRecoveryConsumer(x, x.DeadLetterQueueRecovery!, runtime, logger))
            .ToArray());
    }

    /// <summary>
    /// Recovers dead letters from the sources in <paramref name="settings"/> on <paramref name="transport"/> only
    /// </summary>
    public AzureServiceBusDeadLetterQueueListener(AzureServiceBusTransport transport, IWolverineRuntime runtime,
        AzureServiceBusDeadLetterQueueRecoverySettings settings,
        ILogger<AzureServiceBusDeadLetterQueueListener> logger)
    {
        _logger = logger;
        var consumer = new AzureServiceBusDeadLetterRecoveryConsumer(transport, settings, runtime, logger);
        _consumers = new Lazy<AzureServiceBusDeadLetterRecoveryConsumer[]>(() => [consumer]);
    }

    internal IReadOnlyList<AzureServiceBusDeadLetterRecoveryConsumer> Consumers => _consumers.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consumers = _consumers.Value;
        if (consumers.Length == 0)
        {
            _logger.LogDebug("No Azure Service Bus broker enables dead letter queue recovery");
            return;
        }

        // Each consumer isolates its own failures, and never throws out of here
        await Task.WhenAll(consumers.Select(x => x.RunAsync(stoppingToken)));
    }
}

/// <summary>
/// Marks the Azure Service Bus dead letter queue recovery services as registered, once for the whole application
/// </summary>
internal class AzureServiceBusDeadLetterQueueRecoveryRegistration;

