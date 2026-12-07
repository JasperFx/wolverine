using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;

namespace Wolverine.RabbitMQ.Internal;

/// <summary>
/// Dead letter queue recovery settings for one Rabbit MQ broker: which of its queues are read for dead letter
/// recovery. Each broker has its own on <see cref="RabbitMqTransport.DeadLetterQueueRecovery"/>
/// </summary>
public class DeadLetterQueueRecoverySettings
{
    /// <summary>
    /// The dead letter queues on this broker to recover from. When empty, the broker's own
    /// <see cref="RabbitMqTransport.DeadLetterQueue"/> is read
    /// </summary>
    public List<string> QueueNames { get; } = new();

    /// <summary>
    /// How many dead letters each recovery consumer takes from Rabbit MQ at a time, so the
    /// database is not overwhelmed. The default is 10
    /// </summary>
    public ushort PrefetchCount { get; set; } = 10;
}

/// <summary>
/// Marks the dead letter queue recovery services as registered, once for the whole application
/// </summary>
internal class DeadLetterQueueRecoveryRegistration;

/// <summary>
/// Background service that listens to one or more RabbitMQ dead letter queues and recovers
/// messages into Wolverine's persistent dead letter storage (wolverine_dead_letters table).
/// This bridges the gap between RabbitMQ's native DLX mechanism and Wolverine's database-backed
/// dead letter management, enabling CritterWatch to query, replay, and discard dead letters.
/// It runs an independent consumer, over its own connection, for every Rabbit MQ broker that
/// enables recovery, so one broker's failures never stop another's recovery (GH-6049), and for every tenant of
/// such a broker over the tenant's own connection, so one tenant's outage never stops the others (GH-6072)
/// </summary>
public class DeadLetterQueueListener : BackgroundService
{
    private readonly IWolverineRuntime _runtime;
    private readonly ILogger<DeadLetterQueueListener> _logger;
    private readonly Lazy<DeadLetterQueueRecoveryConsumer[]> _consumers;

    /// <summary>
    /// Recovers dead letters for every Rabbit MQ broker in the application that enables dead letter queue
    /// recovery, each with its own <see cref="RabbitMqTransport.DeadLetterQueueRecovery"/> settings
    /// </summary>
    public DeadLetterQueueListener(IWolverineRuntime runtime, ILogger<DeadLetterQueueListener> logger)
    {
        _runtime = runtime;
        _logger = logger;
        _consumers = new Lazy<DeadLetterQueueRecoveryConsumer[]>(() => _runtime.Options.Transports
            .OfType<RabbitMqTransport>()
            .Where(x => x.EnableDeadLetterQueueRecovery)
            .SelectMany(x => DeadLetterQueueRecoveryConsumer
                .ForTenants(x, x.DeadLetterQueueRecovery, _runtime, _logger)
                .Prepend(new DeadLetterQueueRecoveryConsumer(x, x.DeadLetterQueueRecovery, _runtime, _logger)))
            .ToArray());
    }

    /// <summary>
    /// Recovers dead letters from the queues in <paramref name="settings"/> on <paramref name="transport"/> only
    /// </summary>
    public DeadLetterQueueListener(RabbitMqTransport transport, IWolverineRuntime runtime,
        DeadLetterQueueRecoverySettings settings, ILogger<DeadLetterQueueListener> logger)
    {
        _runtime = runtime;
        _logger = logger;
        var consumer = new DeadLetterQueueRecoveryConsumer(transport, settings, runtime, logger);
        _consumers = new Lazy<DeadLetterQueueRecoveryConsumer[]>(() => [consumer]);
    }

    internal IReadOnlyList<DeadLetterQueueRecoveryConsumer> Consumers => _consumers.Value;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var consumers = _consumers.Value;
        if (consumers.Length == 0)
        {
            _logger.LogDebug("No Rabbit MQ broker enables dead letter queue recovery");
            return;
        }

        // Each consumer retries on its own, and never throws out of here
        await Task.WhenAll(consumers.Select(x => x.RunAsync(stoppingToken)));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        // GH-5314. A host can be stopped twice at the same time, e.g. WebApplicationFactory's teardown racing
        // RunJasperFxCommands, so this is idempotent, safe to call concurrently, and never throws
        await Task.WhenAll(_consumers.Value.Select(x => x.CloseAsync(cancellationToken)));

        await base.StopAsync(cancellationToken);
    }
}

/// <summary>
/// Synthetic exception type used when recovering dead letters from RabbitMQ.
/// Carries the original exception type name and message reconstructed from headers.
/// </summary>
public class DeadLetterRecoveredException : Exception
{
    public string OriginalExceptionType { get; }

    public DeadLetterRecoveredException(string originalExceptionType, string message)
        : base(message)
    {
        OriginalExceptionType = originalExceptionType;
    }

    public override string ToString() => $"{OriginalExceptionType}: {Message}";
}
