using JasperFx.Core;
using Microsoft.Extensions.Logging;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using Wolverine.Runtime;
using Wolverine.Transports;

namespace Wolverine.Persistence.Durability;

/// <summary>
/// GH-7091. The messages a failed handler attempt stored in its own transaction. The commit of that transaction may have
/// applied even though it reported an error, as when the connection drops while the reply is on its way. The rows are
/// then in the database and owned by this node, but the attempt's messages were discarded from memory, and nothing
/// recovers the rows of a live node before <see cref="DurabilitySettings.OutboxStaleTime" />, an hour by default.
///
/// <para>
/// So a failed attempt leaves the ids here, and once the message store answers again the ones that turn out to be there
/// are released to any node, for the ordinary outbox and inbox recovery to pick up. A commit that really failed left no
/// rows, and there is nothing to do.
/// </para>
/// <para>
/// GH-7098. The same goes for the commit of an HTTP endpoint, and of an outbox the application enrolled itself. That
/// outbox still holds its messages, and the application may try again with it, so what <see cref="Track" /> returns takes
/// them back: see <see cref="Withdraw" />.
/// </para>
/// </summary>
/// <remarks>
/// <para>
/// Nothing is sent twice by this: a message only gets here from an attempt that failed before its outgoing messages were
/// flushed, so no sending agent and no local queue ever had it, and it is forgotten once it has been released. A context
/// that does flush its messages after all withdraws them first, and leaves out any that were released already. When
/// the node is ejected (<see cref="DurabilitySettings.OutboxFence" />) its rows are released by that path, so what is
/// waiting here is dropped rather than released a second time from under whoever recovered it.
/// </para>
/// <para>
/// The store is asked more than once before a message is given up on, because the server can still be applying a commit
/// the client has already timed out on. Checks the store could not answer do not count.
/// </para>
/// </remarks>
internal sealed class UnconfirmedOutgoing
{
    /// <summary>
    /// The most messages remembered at once. During a long outage every failed attempt adds some
    /// </summary>
    internal const int MaximumTracked = 50_000;

    private const int BatchSize = 100;

    private readonly DurabilitySettings _settings;
    private readonly ILogger _logger;
    private readonly CancellationToken _cancellation;
    private readonly object _locker = new();
    private readonly List<Item> _items = [];
    private Task? _loop;
    private bool _warnedFull;

    public UnconfirmedOutgoing(DurabilitySettings settings, ILogger logger, CancellationToken cancellation)
    {
        _settings = settings;
        _logger = logger;
        _cancellation = cancellation;
    }

    /// <summary>
    /// How long after the failure, and then after each answer that found nothing, the store is asked. Internal for tests
    /// </summary>
    internal TimeSpan[] CheckDelays { get; set; } = [1.Seconds(), 5.Seconds(), 30.Seconds()];

    /// <summary>
    /// How long to wait after a check the store could not answer. Internal for tests
    /// </summary>
    internal TimeSpan RetryDelay { get; set; } = 2.Seconds();

    internal int Count
    {
        get
        {
            lock (_locker) return _items.Count;
        }
    }

    /// <summary>
    /// Remember the durable messages of an attempt that failed with a transaction of its own (a Marten session, a
    /// DbContext and so on)
    /// </summary>
    /// <returns>What is being checked, for <see cref="Withdraw" />. Null when there is nothing to check</returns>
    public IReadOnlyList<Item>? Track(IReadOnlyList<Envelope> envelopes, IMessageStore defaultStore)
    {
        var owner = _settings.OutgoingOwnerId;

        // Written for any node from the start, so already recoverable
        if (owner == TransportConstants.AnyNode) return null;

        List<Item>? items = null;
        foreach (var envelope in envelopes)
        {
            if (envelope?.Destination == null || envelope.Sender is not { IsDurable: true }) continue;

            var isIncoming = envelope.Destination.Scheme == TransportConstants.Local ||
                             envelope.Status == EnvelopeStatus.Incoming;

            // A scheduled message's inbox row, and one its full local queue left to recovery, belong to any node
            if (envelope.Status == EnvelopeStatus.Scheduled) continue;
            if (isIncoming && envelope.LeftInInboxForRecovery) continue;

            var store = envelope.Store ?? defaultStore;
            if (store is NullMessageStore) continue;

            // Only what identifies the row, not the message
            var row = new Envelope
            {
                Id = envelope.Id, Destination = envelope.Destination, TenantId = envelope.TenantId, Store = store
            };

            (items ??= []).Add(new Item(row, store, isIncoming, owner, Volatile.Read(ref _settings.OutboxFence),
                Environment.TickCount64 + (long)CheckDelays[0].TotalMilliseconds));
        }

        if (items == null) return null;

        lock (_locker)
        {
            if (_items.Count + items.Count > MaximumTracked)
            {
                if (!_warnedFull)
                {
                    _warnedFull = true;
                    _logger.LogWarning(
                        "More than {Maximum} messages of failed transactions are waiting to be checked against the message store. Any more are not checked: if such a transaction did commit, its messages are recovered when this node stops, or by the stale outbox and inbox sweeps",
                        MaximumTracked);
                }

                return null;
            }

            _items.AddRange(items);
            _loop ??= Task.Run(runAsync, CancellationToken.None);
        }

        return items;
    }

    /// <summary>
    /// GH-7098. The context that holds these messages is about to send them itself, or to have them checked again after
    /// another failure. They are not released from here on
    /// </summary>
    /// <returns>
    /// The ids of the messages that were released already, which the recovery sends, so the context must not. Null for none
    /// </returns>
    public HashSet<Guid>? Withdraw(IReadOnlyList<Item> items)
    {
        HashSet<Guid>? released = null;
        lock (_locker)
        {
            foreach (var item in items)
            {
                if (item.IsReleased)
                {
                    (released ??= []).Add(item.Row.Id);
                }
                else
                {
                    item.IsWithdrawn = true;
                }
            }

            _items.RemoveAll(x => x.IsWithdrawn);
        }

        return released;
    }

    // Runs only while there is something to check
    private async Task runAsync()
    {
        while (true)
        {
            Item[] due;
            lock (_locker)
            {
                // A stopping node releases everything it owns
                if (_items.Count == 0 || _cancellation.IsCancellationRequested)
                {
                    _items.Clear();
                    _warnedFull = false;
                    _loop = null;
                    return;
                }

                var now = Environment.TickCount64;
                due = _items.Where(x => x.DueAt <= now).ToArray();
            }

            if (due.Length == 0)
            {
                try
                {
                    // Short, because a message added meanwhile can be due before the ones already here
                    await Task.Delay(250.Milliseconds(), _cancellation).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The top of the loop ends it
                }

                continue;
            }

            var settled = new HashSet<Item>();
            foreach (var group in due.GroupBy(x => (x.Store, x.Row.TenantId, x.IsIncoming, x.OwnerId)))
            {
                foreach (var batch in group.Chunk(BatchSize))
                {
                    await checkAsync(group.Key.Store, group.Key.TenantId, group.Key.IsIncoming, group.Key.OwnerId, batch,
                        settled).ConfigureAwait(false);
                }
            }

            if (settled.Count > 0)
            {
                lock (_locker) _items.RemoveAll(settled.Contains);
            }
        }
    }

    private async Task checkAsync(IMessageStore store, string? tenantId, bool isIncoming, int ownerId, Item[] batch,
        HashSet<Item> settled)
    {
        try
        {
            var database = await databaseFor(store, tenantId).ConfigureAwait(false);
            if (database.HasDisposed)
            {
                // A tenant that was removed, or the application is stopping
                foreach (var item in batch) settled.Add(item);
                return;
            }

            var rows = isIncoming
                ? await findIncomingAsync(database, batch).ConfigureAwait(false)
                : await findOutgoingAsync(database, batch, ownerId).ConfigureAwait(false);

            // Read after the query and right before the release: an ejection since the message was tracked releases the
            // rows itself, and the owner read here may already be a new claim
            var fence = Volatile.Read(ref _settings.OutboxFence);
            foreach (var item in batch.Where(x => x.Fence != fence)) settled.Add(item);

            // From here on a message is either the recovery's to send or, when it was withdrawn, its context's. It stays
            // the recovery's when the release fails, and is released again by the next check
            Item[] stranded;
            lock (_locker)
            {
                foreach (var item in batch.Where(x => x.IsWithdrawn)) settled.Add(item);

                stranded = batch.Where(x => !settled.Contains(x) && rows.Contains(x.Row.Id)).ToArray();
                foreach (var item in stranded) item.IsReleased = true;
            }

            if (stranded.Length > 0)
            {
                var envelopes = stranded.Select(x => x.Row).ToArray();
                if (isIncoming)
                {
                    await database.ReassignIncomingAsync(TransportConstants.AnyNode, envelopes).ConfigureAwait(false);
                }
                else
                {
                    await database.Outbox.DiscardAndReassignOutgoingAsync([], envelopes, TransportConstants.AnyNode)
                        .ConfigureAwait(false);
                }

                foreach (var item in stranded) settled.Add(item);

                _logger.LogWarning(
                    "Found {Count} stored messages of a transaction that reported an error but did commit. Released them to be recovered and sent: {EnvelopeIds}",
                    stranded.Length, string.Join(", ", stranded.Select(x => x.Row.Id)));
            }

            foreach (var item in batch.Where(x => !settled.Contains(x)))
            {
                item.Checks++;
                if (item.Checks >= CheckDelays.Length)
                {
                    // Not there: the commit really failed
                    settled.Add(item);
                }
                else
                {
                    item.DueAt = Environment.TickCount64 + (long)CheckDelays[item.Checks].TotalMilliseconds;
                }
            }
        }
        catch (RemovedTenantException)
        {
            foreach (var item in batch) settled.Add(item);
        }
        catch (Exception e)
        {
            _logger.LogDebug(e,
                "Unable to check {Count} messages of failed transactions against message store {Store}. Trying again",
                batch.Length, store.Uri);

            foreach (var item in batch)
            {
                item.DueAt = Environment.TickCount64 + (long)RetryDelay.TotalMilliseconds;
            }
        }
    }

    private static async Task<HashSet<Guid>> findOutgoingAsync(IMessageStore database, Item[] batch, int ownerId)
    {
        var envelopes = batch.Select(x => x.Row).ToArray();

        // Every store that ships with Wolverine. The release does nothing where there is no row, so for one that
        // cannot say which rows this node owns it is made for all of them
        var outbox = database as IOutboxScheduledMessages ?? database.Outbox as IOutboxScheduledMessages;
        if (outbox == null) return envelopes.Select(x => x.Id).ToHashSet();

        var rows = await outbox.LoadClaimedOutgoingAsync(envelopes, ownerId).ConfigureAwait(false);
        return rows.Select(x => x.Id).ToHashSet();
    }

    private async Task<HashSet<Guid>> findIncomingAsync(IMessageStore database, Item[] batch)
    {
        var found = new HashSet<Guid>();
        foreach (var item in batch)
        {
            if (await database.Inbox.ExistsAsync(item.Row, _cancellation).ConfigureAwait(false)) found.Add(item.Row.Id);
        }

        return found;
    }

    private static async ValueTask<IMessageStore> databaseFor(IMessageStore store, string? tenantId)
    {
        if (store is not MultiTenantedMessageStore tenanted) return store;

        return tenantId.IsEmpty() ? tenanted.Main : await tenanted.GetDatabaseAsync(tenantId).ConfigureAwait(false);
    }

    internal sealed class Item(Envelope row, IMessageStore store, bool isIncoming, int ownerId, int fence, long dueAt)
    {
        public Envelope Row { get; } = row;
        public IMessageStore Store { get; } = store;
        public bool IsIncoming { get; } = isIncoming;
        public int OwnerId { get; } = ownerId;
        public int Fence { get; } = fence;
        public long DueAt { get; set; } = dueAt;
        public int Checks { get; set; }

        // GH-7098. At most one of these is ever set, under the lock
        public bool IsReleased { get; set; }
        public bool IsWithdrawn { get; set; }
    }
}
