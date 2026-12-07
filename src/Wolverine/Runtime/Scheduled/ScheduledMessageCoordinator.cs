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
    /// GH-6222. Lists the scheduled messages matching the query wherever <see cref="CancelAsync" /> reaches them, each
    /// once, with where it is held and whether it can still be cancelled. Every in-process holder (the outbox rows, the
    /// natively scheduled messages and the in-memory schedulers) is read whole, as the change API reads them. Each store
    /// is read only through the last row of the requested page in its own order, so a page costs the stores no more
    /// than paging the stores themselves; its total count comes from the store
    /// </summary>
    /// <remarks>
    /// Rows are ordered by execution time. Rows due at the same time keep each holder's own order: a store's
    /// (execution time, then envelope id as the database orders it), and envelope id for the in-process holders, stores
    /// first. That keeps the order the same from one page to the next however the database orders its ids
    /// </remarks>
    public static async Task<ScheduledMessageResults> QueryAsync(IWolverineRuntime runtime,
        IMessageStore? contextStore, ScheduledMessageQuery query, string? tenantId, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(query);

        var now = runtime.DurabilitySettings.Clock.GetUtcNow();
        var scoped = Scope(query, tenantId);
        var pageNumber = query.PageNumber <= 0 ? 1 : query.PageNumber;
        var pageSize = Math.Max(query.PageSize, 0);

        // Every row through the end of the requested page, from every holder
        var window = pageSize == 0 ? 0 : (int)Math.Min((long)pageNumber * pageSize, int.MaxValue);

        var counts = Enum.GetValues<ScheduledMessageSource>().ToDictionary(x => x, _ => 0);
        var listed = new HashSet<Guid>();
        var rows = new List<(ScheduledMessageSummary Summary, int Holder, int Position)>();

        var stores = StoresFor(runtime, contextStore);
        Uri? databaseUri = null;

        var inProcess = runtime is WolverineRuntime wolverineRuntime
            ? await listInProcessAsync(wolverineRuntime, stores, scoped, now, token).ConfigureAwait(false)
            : [];

        foreach (var summary in inProcess)
        {
            listed.Add(summary.Id);
            counts[summary.Source]++;
        }

        for (var i = 0; i < stores.Count; i++)
        {
            var storeQuery = ScheduledMessageChanges.Unpaged(scoped);
            storeQuery.PageNumber = 1;
            storeQuery.PageSize = window;

            var results = await stores[i].ScheduledMessages.QueryAsync(storeQuery, token).ConfigureAwait(false);
            databaseUri ??= results.DatabaseUri;

            var duplicates = 0;
            for (var position = 0; position < results.Messages.Count; position++)
            {
                var summary = results.Messages[position];
                if (!listed.Add(summary.Id))
                {
                    duplicates++;
                    continue;
                }

                summary.Source = ScheduledMessageSource.Store;
                summary.IsCancellable = ScheduledMessageChanges.IsWaiting(summary.ScheduledTime, now);
                rows.Add((summary, i, position));
            }

            counts[ScheduledMessageSource.Store] += Math.Max(results.TotalCount - duplicates, 0);
        }

        // The in-process holders after the stores among rows due at the same time
        var ordered = inProcess
            .OrderBy(x => x.ScheduledTime ?? DateTimeOffset.MaxValue)
            .ThenBy(x => x.Id)
            .ToList();

        for (var position = 0; position < ordered.Count; position++)
        {
            rows.Add((ordered[position], stores.Count, position));
        }

        var all = rows
            .OrderBy(x => x.Summary.ScheduledTime ?? DateTimeOffset.MaxValue)
            .ThenBy(x => x.Holder)
            .ThenBy(x => x.Position)
            .Select(x => x.Summary);

        var messages = pageSize == 0
            ? all.ToList()
            : all.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToList();

        return new ScheduledMessageResults
        {
            PageNumber = pageNumber,
            TotalCount = counts.Values.Sum(),
            DatabaseUri = databaseUri ?? (runtime as WolverineRuntime)?.InMemoryScheduled.Uri,
            Messages = messages,
            CountsBySource = counts
        };
    }

    // The outbox rows, the natively scheduled messages and the in-memory schedulers, each message once, as the change
    // API answers for it: an outbox row the outbox can still change is the outbox's, and one a sending agent is already
    // sending is the broker's once the broker's handle is known
    private static async Task<List<ScheduledMessageSummary>> listInProcessAsync(WolverineRuntime runtime,
        IReadOnlyList<IMessageStore> stores, ScheduledMessageQuery query, DateTimeOffset now, CancellationToken token)
    {
        var list = new List<ScheduledMessageSummary>();
        var listed = new HashSet<Guid>();

        void add(ScheduledMessageSummary summary)
        {
            if (listed.Add(summary.Id)) list.Add(summary);
        }

        var outbox = (await OutboxScheduledMessages.ListAsync(runtime, stores, query, now, token).ConfigureAwait(false))
            .ToDictionary(x => x.Row.Id);

        var natives = await runtime.NativeScheduled.CandidatesAsync(runtime, query, now, token, forgetDue: false)
            .ConfigureAwait(false);

        foreach (var native in natives)
        {
            if (outbox.TryGetValue(native.EnvelopeId, out var row))
            {
                if (row.IsCancellable || native.NativeHandle == null) continue;

                // Being sent from the outbox, and the broker already has it
                outbox.Remove(native.EnvelopeId);
            }

            add(NativeScheduledMessages.ToSummary(runtime, native));
        }

        foreach (var (envelope, isCancellable) in outbox.Values)
        {
            var summary = ScheduledMessageFacts.For(envelope, envelope.ScheduledTime)
                .ToSummary(envelope.SentAt, envelope.Attempts);
            summary.Source = ScheduledMessageSource.Outbox;
            summary.IsCancellable = isCancellable;
            add(summary);
        }

        var inMemory = await runtime.InMemoryScheduled.QueryAsync(ScheduledMessageChanges.Unpaged(query), token)
            .ConfigureAwait(false);
        foreach (var summary in inMemory.Messages)
        {
            summary.Source = ScheduledMessageSource.InMemory;

            // Only a job that has not fired is listed, and it can be taken off its timer
            summary.IsCancellable = true;
            add(summary);
        }

        return list;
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
