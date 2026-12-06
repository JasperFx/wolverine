using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Transports;

namespace Wolverine.Runtime.Scheduled;

/// <summary>
/// GH-6187. Cancels or reschedules scheduled messages wherever Wolverine holds them: messages still waiting unsent in a
/// durable outbox (GH-6200), messages a broker scheduled natively (reported, or cancelled where the transport supports
/// it), the in-memory schedulers, and every message store, main and ancillary, routed to the tenant's database where
/// there is one
/// </summary>
internal static class ScheduledMessageCoordinator
{
    public static async Task<ScheduledMessageChangeResult> CancelAsync(IWolverineRuntime runtime,
        IMessageStore? contextStore, ScheduledMessageQuery query, string? tenantId, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(query);
        ScheduledMessageSagaFilter.AssertHasCriteria(query);

        var now = runtime.DurabilitySettings.Clock.GetUtcNow();
        var scoped = Scope(query, tenantId);
        var result = ScheduledMessageChangeResult.None;

        var stores = StoresFor(runtime, contextStore);

        if (runtime is WolverineRuntime wolverineRuntime)
        {
            // GH-6200. First the messages still waiting in an outbox, unsent, so the broker never gets them
            var outbox = await OutboxScheduledMessages.TryCancelAsync(wolverineRuntime, stores, scoped, now, token)
                .ConfigureAwait(false);
            result += outbox.Result;

            result += await wolverineRuntime.NativeScheduled.TryCancelAsync(runtime, scoped, now, token, outbox)
                .ConfigureAwait(false);
            result += outbox.BeingSentTooLate();
            result += wolverineRuntime.InMemoryScheduled.TryCancel(scoped);
        }

        foreach (var store in stores)
        {
            result += await store.ScheduledMessages.TryCancelAsync(scoped, now, token).ConfigureAwait(false);
        }

        result = accountForEveryNamedId(query, result);

        runtime.Logger.LogDebug("Cancelled scheduled messages matching {Query}: {Result}", describe(scoped), result);
        return result;
    }

    public static async Task<ScheduledMessageChangeResult> RescheduleAsync(IWolverineRuntime runtime,
        IMessageStore? contextStore, ScheduledMessageQuery query, DateTimeOffset newExecutionTime, string? tenantId,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(query);
        ScheduledMessageSagaFilter.AssertHasCriteria(query);

        var now = runtime.DurabilitySettings.Clock.GetUtcNow();
        var scoped = Scope(query, tenantId);
        var result = ScheduledMessageChangeResult.None;

        var stores = StoresFor(runtime, contextStore);

        if (runtime is WolverineRuntime wolverineRuntime)
        {
            // GH-6200. First the messages still waiting in an outbox, unsent, so the broker gets them at the new time
            var outbox = await OutboxScheduledMessages
                .TryRescheduleAsync(wolverineRuntime, stores, scoped, newExecutionTime, now, token)
                .ConfigureAwait(false);
            result += outbox.Result;

            result += await wolverineRuntime.NativeScheduled.TryRescheduleAsync(runtime, scoped, newExecutionTime, now,
                    token, outbox)
                .ConfigureAwait(false);
            result += outbox.BeingSentTooLate();
            result += wolverineRuntime.InMemoryScheduled.TryReschedule(scoped, newExecutionTime);
        }

        foreach (var store in stores)
        {
            result += await store.ScheduledMessages.TryRescheduleAsync(scoped, newExecutionTime, now, token)
                .ConfigureAwait(false);
        }

        result = accountForEveryNamedId(query, result);

        runtime.Logger.LogDebug("Rescheduled scheduled messages matching {Query} to {ExecutionTime}: {Result}",
            describe(scoped), newExecutionTime, result);
        return result;
    }

    /// <summary>
    /// The query as the stores see it: the bus's tenant when the query names none, and for every named envelope id
    /// the id of the wrapper a scheduled send is stored under too
    /// </summary>
    internal static ScheduledMessageQuery Scope(ScheduledMessageQuery query, string? tenantId)
    {
        var scoped = ScheduledMessageChanges.Unpaged(query);

        // The default tenant is no tenant at all: a context without one reports it
        if (scoped.TenantId == StorageConstants.DefaultTenantId) scoped.TenantId = null;
        if (scoped.TenantId.IsEmpty() && tenantId.IsNotEmpty() && tenantId != StorageConstants.DefaultTenantId)
        {
            scoped.TenantId = tenantId;
        }

        if (query.MessageIds.Length > 0)
        {
            scoped.MessageIds = query.MessageIds
                .Concat(query.MessageIds.Select(EnvelopeIds.ScheduledSendWrapperIdFor))
                .Distinct()
                .ToArray();
        }

        return scoped;
    }

    /// <summary>
    /// The main store and every ancillary store once each, leaving out the store-less placeholder: without a message
    /// store, scheduled messages live in memory and are already covered there
    /// </summary>
    internal static IReadOnlyList<IMessageStore> StoresFor(IWolverineRuntime runtime, IMessageStore? contextStore)
    {
        var stores = new List<IMessageStore>();
        var seen = new HashSet<Uri>();

        void add(IMessageStore? store)
        {
            if (store == null || store is NullMessageStore) return;

            // A multi-tenanted store answers for its main database when no tenant is named
            var key = store is MultiTenantedMessageStore tenanted ? tenanted.Main.Uri : store.Uri;
            if (seen.Add(key)) stores.Add(store);
        }

        add(runtime.Storage);
        add(contextStore);

        foreach (var ancillary in runtime.Stores.AncillaryStores())
        {
            add(ancillary);
        }

        return stores;
    }

    // Asked by id, a message is either changed, natively scheduled, or too late. One that already ran is gone from
    // every store, so the stores could not count it themselves
    private static ScheduledMessageChangeResult accountForEveryNamedId(ScheduledMessageQuery query,
        ScheduledMessageChangeResult result)
    {
        if (query.MessageIds.Length == 0) return result;

        var named = query.MessageIds.Distinct().Count();
        var unaccounted = named - result.Cancelled - result.Rescheduled - result.NotCancellable;

        return unaccounted > result.TooLate ? result with { TooLate = unaccounted } : result;
    }

    private static string describe(ScheduledMessageQuery query)
    {
        var parts = new List<string>();
        if (query.GroupId != null) parts.Add($"GroupId={query.GroupId}");
        if (query.MessageType != null) parts.Add($"MessageType={query.MessageType}");
        if (query.MessageIds.Length > 0) parts.Add($"{query.MessageIds.Length} id(s)");
        if (query.SagaId != null) parts.Add($"SagaId={query.SagaId}");
        if (query.TenantId != null) parts.Add($"TenantId={query.TenantId}");
        if (query.ExecutionTimeFrom.HasValue) parts.Add($"From={query.ExecutionTimeFrom}");
        if (query.ExecutionTimeTo.HasValue) parts.Add($"To={query.ExecutionTimeTo}");

        return parts.Join(", ");
    }
}
