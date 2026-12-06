using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Transports.Sending;

namespace Wolverine.Persistence.Durability;

/// <summary>
/// GH-3475. Where the main message store keeps the broker's handle on every message a broker scheduled natively for
/// a transport that can cancel it (Azure Service Bus with <c>EnableNativeScheduledCancellation()</c>), so that any
/// node, including one started after a restart, can cancel or reschedule it. One row per envelope id: the broker's
/// handle (the Azure Service Bus sequence number), the destination and tenant that say which sender scheduled it, the
/// facts a <see cref="ScheduledMessageQuery"/> matches on, and a copy of the envelope for rescheduling.
/// </summary>
/// <remarks>
/// Opt-in through <see cref="DurabilitySettings.TrackNativeScheduledMessages"/>, which the transport's own option
/// flips. Providers return <see cref="NullNativeScheduledMessageStore.Instance"/> (and skip provisioning the table)
/// when it is off, so an upgrade is a no-op for anyone who has not asked for the feature. A store with no answer of
/// its own also inherits the null store, and then natively scheduled messages can only be cancelled from the
/// process that scheduled them.
/// </remarks>
public interface INativeScheduledMessageStore
{
    /// <summary>
    /// False for the null store: nothing is kept, and nothing is found
    /// </summary>
    bool Enabled { get; }

    /// <summary>
    /// Keep the broker's handle on a natively scheduled message, replacing any handle already kept for the same
    /// envelope id
    /// </summary>
    Task StoreNativeScheduledAsync(NativeScheduledMessage message, CancellationToken token);

    /// <summary>
    /// The kept handles matching the query, including ones already due. The query's paging is ignored
    /// </summary>
    Task<IReadOnlyList<NativeScheduledMessage>> FindNativeScheduledAsync(ScheduledMessageQuery query,
        CancellationToken token);

    /// <summary>
    /// Forget these envelope ids: cancelled, too late, or rescheduled under a new handle
    /// </summary>
    Task DeleteNativeScheduledAsync(Guid[] envelopeIds, CancellationToken token);

    /// <summary>
    /// Forget every handle whose message was due at or before <paramref name="now"/>. The broker has delivered it,
    /// so there is nothing left to cancel
    /// </summary>
    Task DeleteDueNativeScheduledAsync(DateTimeOffset now, CancellationToken token);
}

/// <summary>
/// GH-3475. Keeps nothing. Natively scheduled messages are then only remembered by the process that scheduled them
/// </summary>
public sealed class NullNativeScheduledMessageStore : INativeScheduledMessageStore
{
    public static NullNativeScheduledMessageStore Instance { get; } = new();

    public bool Enabled => false;

    public Task StoreNativeScheduledAsync(NativeScheduledMessage message, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<NativeScheduledMessage>> FindNativeScheduledAsync(ScheduledMessageQuery query,
        CancellationToken token)
    {
        return Task.FromResult<IReadOnlyList<NativeScheduledMessage>>([]);
    }

    public Task DeleteNativeScheduledAsync(Guid[] envelopeIds, CancellationToken token)
    {
        return Task.CompletedTask;
    }

    public Task DeleteDueNativeScheduledAsync(DateTimeOffset now, CancellationToken token)
    {
        return Task.CompletedTask;
    }
}
