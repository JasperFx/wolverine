using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Transports;

namespace Wolverine.Runtime.Scheduled;

/// <summary>
/// GH-6200. Cancels or reschedules scheduled messages that still wait in a durable outbox, unsent. That is a message
/// bound for a broker that schedules natively (Azure Service Bus, Amazon SQS and the like): Wolverine keeps it in the
/// outbox until the sending agent hands it to the broker, and cancelling it there is the last chance to cancel it at
/// all for most brokers.
/// </summary>
/// <remarks>
/// <para>
/// A row is only ever changed by a statement conditional on its owner, the same rule the outbox recovery claims rows
/// by, so the sending agent is never raced:
/// </para>
/// <list type="bullet">
/// <item>A row no node owns (owner 0) waits for the outbox recovery. It is changed only while it is still unowned, and
/// the recovery sends what it actually claimed, read back after the claim
/// (<see cref="IOutboxScheduledMessages.LoadClaimedOutgoingAsync"/>), so it never sends a copy it read before the change.</item>
/// <item>A row this node owns is changed only while its envelope waits in this node's durable sending agent for the
/// sender to come back, under the lock the agent takes before it sends what is waiting. Otherwise the agent is sending
/// it, so it is too late.</item>
/// <item>A row another node owns is that node's to send, so it is too late.</item>
/// <item>Under <see cref="DurabilityMode.ServerlessWithOutbox"/> every row is written unowned and sent right away, so it
/// is too late.</item>
/// </list>
/// <para>
/// A message too late here that this process already handed to a broker able to cancel it
/// (<see cref="Transports.Sending.ISupportNativeScheduledCancellation"/>) is left for that broker instead.
/// </para>
/// </remarks>
internal static class OutboxScheduledMessages
{
    internal sealed class Outcome
    {
        public ScheduledMessageChangeResult Result { get; set; } = ScheduledMessageChangeResult.None;

        /// <summary>
        /// The envelope ids answered for here, which the natively scheduled messages must leave alone
        /// </summary>
        public HashSet<Guid> Answered { get; } = new();

        /// <summary>
        /// The envelope ids of rows a sending agent is sending, or another node owns. Too late here, unless a broker
        /// that can cancel them already has them, which the natively scheduled messages find out
        /// </summary>
        public HashSet<Guid> BeingSent { get; } = new();

        /// <summary>
        /// The ids in <see cref="BeingSent"/> that a broker already has, filled in by the natively scheduled messages,
        /// which answer for them instead
        /// </summary>
        public HashSet<Guid> LeftToBroker { get; } = new();

        /// <summary>
        /// Should the natively scheduled messages answer for this message, whose broker handle is known or not?
        /// </summary>
        public bool LeavesToBroker(Guid envelopeId, bool hasNativeHandle)
        {
            if (Answered.Contains(envelopeId)) return false;
            if (!BeingSent.Contains(envelopeId)) return true;
            if (!hasNativeHandle) return false;

            LeftToBroker.Add(envelopeId);
            return true;
        }

        /// <summary>
        /// The messages too late here that no broker took either
        /// </summary>
        public ScheduledMessageChangeResult BeingSentTooLate()
        {
            var tooLate = BeingSent.Count(x => !LeftToBroker.Contains(x));
            return tooLate == 0
                ? ScheduledMessageChangeResult.None
                : new ScheduledMessageChangeResult { TooLate = tooLate };
        }
    }

    public static Task<Outcome> TryCancelAsync(WolverineRuntime runtime, IReadOnlyList<IMessageStore> stores,
        ScheduledMessageQuery query, DateTimeOffset now, CancellationToken token)
    {
        return changeAsync(runtime, stores, query, null, now, token);
    }

    public static Task<Outcome> TryRescheduleAsync(WolverineRuntime runtime, IReadOnlyList<IMessageStore> stores,
        ScheduledMessageQuery query, DateTimeOffset newExecutionTime, DateTimeOffset now, CancellationToken token)
    {
        return changeAsync(runtime, stores, query, newExecutionTime.ToUniversalTime(), now, token);
    }

    private static async Task<Outcome> changeAsync(WolverineRuntime runtime, IReadOnlyList<IMessageStore> stores,
        ScheduledMessageQuery query, DateTimeOffset? newExecutionTime, DateTimeOffset now, CancellationToken token)
    {
        var outcome = new Outcome();
        var seen = new HashSet<Uri>();

        foreach (var store in stores)
        {
            var database = await databaseFor(store, query.TenantId).ConfigureAwait(false);
            if (!seen.Add(database.Uri)) continue;

            var outbox = database as IOutboxScheduledMessages ?? database.Outbox as IOutboxScheduledMessages;
            if (outbox == null) continue;

            var rows = await outbox.LoadOutgoingForScheduledChangesAsync(query, token).ConfigureAwait(false);
            foreach (var row in rows)
            {
                // Only a scheduled message. Everything else in the outbox is an ordinary send
                if (!row.ScheduledTime.HasValue) continue;
                if (!ScheduledMessageFacts.For(row, row.ScheduledTime).Matches(query)) continue;
                if (outcome.Answered.Contains(row.Id) || outcome.BeingSent.Contains(row.Id)) continue;

                var change = await changeRowAsync(runtime, outbox, row, newExecutionTime, now, token)
                    .ConfigureAwait(false);

                switch (change)
                {
                    case RowChange.Changed:
                        outcome.Answered.Add(row.Id);
                        outcome.Result += newExecutionTime.HasValue
                            ? new ScheduledMessageChangeResult { Rescheduled = 1 }
                            : new ScheduledMessageChangeResult { Cancelled = 1 };
                        break;

                    case RowChange.TooLate:
                        outcome.Answered.Add(row.Id);
                        outcome.Result += new ScheduledMessageChangeResult { TooLate = 1 };
                        break;

                    case RowChange.BeingSent:
                        // Too late here. If a broker that can cancel it already has it, that is the broker's to answer
                        outcome.BeingSent.Add(row.Id);
                        break;
                }
            }
        }

        return outcome;
    }

    /// <summary>
    /// GH-6222. An outbox row listed as a scheduled message, and whether cancelling or rescheduling could still change it
    /// in the outbox
    /// </summary>
    internal readonly record struct ListedRow(Envelope Row, bool IsCancellable);

    /// <summary>
    /// GH-6222. The outbox rows holding a scheduled message that matches the query and is not due yet, once each, read
    /// the same way <see cref="TryCancelAsync" /> reads them but changing nothing. A row is cancellable here exactly when
    /// cancelling would change it: it waits in this node's durable sending agent for the sender to come back, or no
    /// node owns it yet. Otherwise a sending agent is sending it
    /// </summary>
    public static async Task<IReadOnlyList<ListedRow>> ListAsync(WolverineRuntime runtime,
        IReadOnlyList<IMessageStore> stores, ScheduledMessageQuery query, DateTimeOffset now, CancellationToken token)
    {
        var listed = new Dictionary<Guid, ListedRow>();
        var seen = new HashSet<Uri>();
        HashSet<Guid>? held = null;

        foreach (var store in stores)
        {
            var database = await databaseFor(store, query.TenantId).ConfigureAwait(false);
            if (!seen.Add(database.Uri)) continue;

            var outbox = database as IOutboxScheduledMessages ?? database.Outbox as IOutboxScheduledMessages;
            if (outbox == null) continue;

            var rows = await outbox.LoadOutgoingForScheduledChangesAsync(query, token).ConfigureAwait(false);
            foreach (var row in rows)
            {
                // Only a scheduled message still waiting for its time. Everything else in the outbox is a send
                if (!row.ScheduledTime.HasValue || !ScheduledMessageChanges.IsWaiting(row.ScheduledTime, now)) continue;
                if (!ScheduledMessageFacts.For(row, row.ScheduledTime).Matches(query)) continue;
                if (listed.ContainsKey(row.Id)) continue;

                held ??= await heldEnvelopeIdsAsync(runtime).ConfigureAwait(false);
                listed[row.Id] = new ListedRow(row, canChange(runtime.DurabilitySettings, row, held));
            }
        }

        return listed.Values.ToList();
    }

    private static async Task<HashSet<Guid>> heldEnvelopeIdsAsync(WolverineRuntime runtime)
    {
        var held = new HashSet<Guid>();
        foreach (var agent in runtime.Endpoints.ActiveSendingAgents().OfType<DurableSendingAgent>())
        {
            held.UnionWith(await agent.HeldEnvelopeIdsAsync().ConfigureAwait(false));
        }

        return held;
    }

    // The same decisions changeRowAsync makes, without making the change
    private static bool canChange(DurabilitySettings settings, Envelope row, HashSet<Guid> held)
    {
        if (settings.Mode == DurabilityMode.ServerlessWithOutbox) return false;

        var owner = row.OwnerId;
        if (owner != TransportConstants.AnyNode && owner != settings.AssignedNodeNumber) return false;

        return held.Contains(row.Id) || owner == TransportConstants.AnyNode;
    }

    private enum RowChange
    {
        Changed,
        TooLate,
        BeingSent
    }

    private static async Task<RowChange> changeRowAsync(WolverineRuntime runtime, IOutboxScheduledMessages outbox,
        Envelope row, DateTimeOffset? newExecutionTime, DateTimeOffset now, CancellationToken token)
    {
        // Due by the application's clock, so it may be on its way already, as everywhere else
        if (!ScheduledMessageChanges.IsWaiting(row.ScheduledTime, now)) return RowChange.TooLate;

        var settings = runtime.DurabilitySettings;

        // Every row is written unowned and sent at once, and a durability pass sends stale rows without claiming them
        if (settings.Mode == DurabilityMode.ServerlessWithOutbox) return RowChange.BeingSent;

        var owner = row.OwnerId;
        if (owner != TransportConstants.AnyNode && owner != settings.AssignedNodeNumber)
        {
            // Another node's to send
            return RowChange.BeingSent;
        }

        Func<Envelope?, Task<bool>> changeStoredRow = async held =>
        {
            bool changed;
            if (newExecutionTime.HasValue)
            {
                row.ScheduledTime = newExecutionTime;
                changed = await outbox.TryReplaceOutgoingAsync(row, owner, token).ConfigureAwait(false);
                if (changed && held != null) held.ScheduledTime = newExecutionTime;
            }
            else
            {
                changed = await outbox.TryDeleteOutgoingAsync(row.Id, owner, token).ConfigureAwait(false);
            }

            return changed;
        };

        // Waiting in this node's durable sending agent for the sender to come back. An unowned row can still be
        // waiting here after the stale outbox sweep released it
        foreach (var agent in runtime.Endpoints.ActiveSendingAgents().OfType<DurableSendingAgent>())
        {
            var held = await agent.TryChangeHeldAsync(row.Id, changeStoredRow, !newExecutionTime.HasValue)
                .ConfigureAwait(false);

            switch (held)
            {
                case HeldEnvelopeChange.Changed:
                    afterChange(runtime, row, newExecutionTime);
                    return RowChange.Changed;

                case HeldEnvelopeChange.NotChanged:
                    // Its row was claimed or sent in the meantime
                    return RowChange.BeingSent;
            }
        }

        // This node owns it, but its sending agent is not holding it, so the agent is sending it
        if (owner != TransportConstants.AnyNode) return RowChange.BeingSent;

        // Unowned, waiting for the outbox recovery, which only sends what it claimed and read back
        if (await changeStoredRow(null).ConfigureAwait(false))
        {
            afterChange(runtime, row, newExecutionTime);
            return RowChange.Changed;
        }

        // Claimed by the recovery in the meantime, or already gone
        return RowChange.BeingSent;
    }

    private static void afterChange(WolverineRuntime runtime, Envelope row, DateTimeOffset? newExecutionTime)
    {
        if (newExecutionTime.HasValue)
        {
            runtime.NativeScheduled.Rescheduled(row);
        }
        else
        {
            runtime.NativeScheduled.Forget(row.Id);
        }

        runtime.Logger.LogDebug("{Change} scheduled message {EnvelopeId} to {Destination} while it waited in the outbox",
            newExecutionTime.HasValue ? "Rescheduled" : "Cancelled", row.Id, row.Destination);
    }

    // A database per tenant answers for the tenant's database, or for its main database when no tenant is named, as
    // the scheduled messages in the inbox do
    private static async ValueTask<IMessageStore> databaseFor(IMessageStore store, string? tenantId)
    {
        if (store is MultiTenantedMessageStore tenanted)
        {
            return tenantId.IsEmpty() ? tenanted.Main : await tenanted.GetDatabaseAsync(tenantId).ConfigureAwait(false);
        }

        return store;
    }
}
