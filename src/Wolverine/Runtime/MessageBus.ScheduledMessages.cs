using System.Diagnostics;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime.Scheduled;
using Wolverine.Transports;

namespace Wolverine.Runtime;

public partial class MessageBus
{
    /// <inheritdoc />
    public Task<ScheduledMessageChangeResult> CancelScheduledAsync(ScheduledMessageQuery query,
        CancellationToken token = default)
    {
        return ScheduledMessageCoordinator.CancelAsync(Runtime, Storage, query, TenantId, token);
    }

    /// <inheritdoc />
    public Task<ScheduledMessageChangeResult> RescheduleScheduledAsync(ScheduledMessageQuery query,
        DateTimeOffset newExecutionTime, CancellationToken token = default)
    {
        return ScheduledMessageCoordinator.RescheduleAsync(Runtime, Storage, query, newExecutionTime, TenantId,
            token);
    }

    /// <inheritdoc />
    public Task<ScheduledMessageResults> QueryScheduledAsync(ScheduledMessageQuery query,
        CancellationToken token = default)
    {
        return ScheduledMessageCoordinator.QueryAsync(Runtime, Storage, query, TenantId, token);
    }

    /// <inheritdoc />
    public async ValueTask<IScheduledMessage> ScheduleWithCancellationAsync<T>(T message, DateTimeOffset time,
        DeliveryOptions? options = null)
    {
        if (message == null)
        {
            throw new ArgumentNullException(nameof(message));
        }

        Runtime.AssertHasStarted();
        assertNotMediatorOnly();

        options ??= new DeliveryOptions();
        options.ScheduledTime = time;
        options.ScheduleDelay = null;
        options = applyTenantContext(options)!;
        options = applySagaGrouping(options, message.GetType())!;

        var outgoing = Runtime.RoutingFor(message.GetType()).RouteForPublish(message, options);
        trackEnvelopeCorrelation(Activity.Current, outgoing);

        if (outgoing.Length == 0)
        {
            Runtime.MessageTracking.NoRoutesFor(new Envelope(message));
            return new ScheduledMessageHandle(Runtime, [], time, options.TenantId);
        }

        // A scheduled send held in Wolverine's store is wrapped, and the handle names the real message
        var ids = outgoing
            .Select(x => x.MessageType == TransportConstants.ScheduledEnvelope && x.Message is Envelope inner
                ? inner.Id
                : x.Id)
            .ToArray();

        await PersistOrSendAsync(outgoing).ConfigureAwait(false);

        return new ScheduledMessageHandle(Runtime, ids, time, options.TenantId);
    }

    /// <inheritdoc />
    public ValueTask<IScheduledMessage> ScheduleWithCancellationAsync<T>(T message, TimeSpan delay,
        DeliveryOptions? options = null)
    {
        // GH-6174: a delay the application asks for is measured on the application's clock
        var time = Runtime.DurabilitySettings.Clock.GetUtcNow().Add(delay);
        return ScheduleWithCancellationAsync(message, time, options);
    }
}

/// <summary>
/// GH-3475 / GH-6187. Holds only the runtime and the envelope ids, so it outlives the bus that scheduled the message
/// </summary>
internal sealed class ScheduledMessageHandle : IScheduledMessage
{
    private readonly IWolverineRuntime _runtime;

    public ScheduledMessageHandle(IWolverineRuntime runtime, Guid[] envelopeIds, DateTimeOffset scheduledTime,
        string? tenantId)
    {
        _runtime = runtime;
        EnvelopeIds = envelopeIds;
        ScheduledTime = scheduledTime;
        TenantId = tenantId;
    }

    public IReadOnlyList<Guid> EnvelopeIds { get; }
    public DateTimeOffset ScheduledTime { get; }
    public string? TenantId { get; }

    public ScheduledMessageQuery ToQuery()
    {
        return new ScheduledMessageQuery { MessageIds = EnvelopeIds.ToArray(), TenantId = TenantId, PageSize = 0 };
    }

    public Task<ScheduledMessageChangeResult> CancelAsync(CancellationToken token = default)
    {
        if (EnvelopeIds.Count == 0) return Task.FromResult(ScheduledMessageChangeResult.None);

        return ScheduledMessageCoordinator.CancelAsync(_runtime, null, ToQuery(), TenantId, token);
    }

    public Task<ScheduledMessageChangeResult> RescheduleAsync(DateTimeOffset newExecutionTime,
        CancellationToken token = default)
    {
        if (EnvelopeIds.Count == 0) return Task.FromResult(ScheduledMessageChangeResult.None);

        return ScheduledMessageCoordinator.RescheduleAsync(_runtime, null, ToQuery(), newExecutionTime, TenantId,
            token);
    }
}
