using JasperFx.Core;
using ImTools;
using Microsoft.Extensions.Logging;

namespace Wolverine.Persistence.Durability;

/// <summary>
/// GH-6458. An inbox that spans more than one database (database-per-tenant storage, ancillary stores) and can hand
/// back a rebuilt receiver's rows one database at a time.
/// </summary>
internal interface IMessageInboxPerDatabaseRelease
{
    /// <summary>
    /// Release the incoming rows <paramref name="ownerId" /> owns at <paramref name="receivedAt" /> in each database
    /// on its own. A database whose release fails gets a deferred release, which runs before the next inbox write to
    /// that database at that address. Returns the databases that were deferred, or null when the inbox has a single
    /// database, so the caller keeps its own (GH-6431) behaviour.
    /// </summary>
    Task<IReadOnlyList<IMessageStore>?> ReleaseIncomingPerDatabaseAsync(int ownerId, Uri receivedAt);
}

/// <summary>
/// GH-6458. Releases of a rebuilt receiver's incoming rows that could not be made because one database was down when
/// its listener restarted. GH-6431 makes a rebuilt receiver hand back what this node owns at its address before it
/// claims anything, and retried that until it landed. With one database per tenant, one tenant database being down
/// kept the listener stopped for every tenant (GH-4435). Instead, each database is released on its own, the listener
/// starts, and the release for a database that was down runs before this node's first inbox write to it at that
/// address. Nothing is retried in the background: a release that ran after a new row was written there would hand
/// that row to another node while it is being handled.
/// </summary>
internal sealed class DeferredInboxReleases
{
    private readonly object _lock = new();

    // False in steady state, so an inbox write pays one volatile read
    private volatile bool _hasPending;

    private ImHashMap<IMessageStore, PendingDatabase> _pending = ImHashMap<IMessageStore, PendingDatabase>.Empty;

    public bool HasPending => _hasPending;

    /// <summary>
    /// The release of <paramref name="ownerId" />'s rows at <paramref name="receivedAt" /> in
    /// <paramref name="database" /> could not be made: run it before the next write there
    /// </summary>
    public void Defer(IMessageStore database, int ownerId, Uri receivedAt)
    {
        lock (_lock)
        {
            if (!_pending.TryFind(database, out var pending))
            {
                pending = new PendingDatabase();
                _pending = _pending.AddOrUpdate(database, pending);
            }

            pending.Addresses = pending.Addresses.AddOrUpdate(receivedAt.ToString(), ownerId);
            _hasPending = true;
        }
    }

    /// <summary>
    /// A release of <paramref name="receivedAt" /> in <paramref name="database" /> has landed, so a deferred one for it
    /// has nothing left to do
    /// </summary>
    public void Forget(IMessageStore database, Uri receivedAt)
    {
        if (!_hasPending) return;
        forget(database, receivedAt.ToString());
    }

    /// <summary>
    /// Run any deferred release that covers <paramref name="envelope" />'s address in <paramref name="database" />.
    /// Throws when it still can't be made, so the write fails the way it would have anyway.
    /// </summary>
    public ValueTask BeforeWriteAsync(IMessageStore database, Envelope envelope)
    {
        return _hasPending ? runPendingAsync(database, [envelope]) : ValueTask.CompletedTask;
    }

    /// <summary>
    /// Run any deferred release that covers one of <paramref name="envelopes" />' addresses in
    /// <paramref name="database" />
    /// </summary>
    public ValueTask BeforeWriteAsync(IMessageStore database, IReadOnlyList<Envelope> envelopes)
    {
        return _hasPending ? runPendingAsync(database, envelopes) : ValueTask.CompletedTask;
    }

    /// <summary>
    /// Release <paramref name="ownerId" />'s rows at <paramref name="receivedAt" /> in each of
    /// <paramref name="databases" />, deferring the ones that fail. Returns the deferred databases.
    /// </summary>
    internal static async Task<IReadOnlyList<IMessageStore>> ReleaseEachAsync(DeferredInboxReleases deferred,
        IReadOnlyList<IMessageStore> databases, int ownerId, Uri receivedAt, ILogger logger)
    {
        var failed = new List<IMessageStore>();
        foreach (var database in databases)
        {
            try
            {
                await database.Inbox.ReleaseIncomingAsync(ownerId, receivedAt).ConfigureAwait(false);
                deferred.Forget(database, receivedAt);
            }
            catch (Exception e)
            {
                logger.LogWarning(e,
                    "Could not hand back the inbox rows this node owns at {Uri} in {Database}. The release runs before this node's next inbox write there. See GH-6458",
                    receivedAt, database.Uri);
                deferred.Defer(database, ownerId, receivedAt);
                failed.Add(database);
            }
        }

        return failed;
    }

    /// <summary>
    /// Test seam: the addresses with a deferred release in <paramref name="database" />
    /// </summary>
    internal IReadOnlyList<string> PendingFor(IMessageStore database)
    {
        return _pending.TryFind(database, out var pending)
            ? pending.Addresses.Enumerate().Select(x => x.Key).ToArray()
            : [];
    }

    private async ValueTask runPendingAsync(IMessageStore database, IReadOnlyList<Envelope> envelopes)
    {
        if (!_pending.TryFind(database, out var pending)) return;
        if (!coversAny(pending, envelopes)) return;

        // One release at a time per database, and an address is only forgotten once its release has landed. A write
        // that waited here re-checks, so it can never be stored before the release, nor have a second release run
        // over the row it stored.
        await pending.Gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var envelope in envelopes)
            {
                var address = envelope.Destination?.ToString();
                if (address == null || !pending.Addresses.TryFind(address, out var ownerId)) continue;

                await database.Inbox.ReleaseIncomingAsync(ownerId, envelope.Destination!).ConfigureAwait(false);
                forget(database, address);
            }
        }
        finally
        {
            pending.Gate.Release();
        }
    }

    private static bool coversAny(PendingDatabase pending, IReadOnlyList<Envelope> envelopes)
    {
        var addresses = pending.Addresses;
        foreach (var envelope in envelopes)
        {
            if (envelope.Destination != null && addresses.TryFind(envelope.Destination.ToString(), out _)) return true;
        }

        return false;
    }

    private void forget(IMessageStore database, string address)
    {
        lock (_lock)
        {
            if (!_pending.TryFind(database, out var pending)) return;

            pending.Addresses = pending.Addresses.Without(address);
            if (!pending.Addresses.IsEmpty) return;

            _pending = _pending.Without(database);
            _hasPending = !_pending.IsEmpty;
        }
    }

    private sealed class PendingDatabase
    {
        public readonly SemaphoreSlim Gate = new(1, 1);

        // received_at address -> the owner id whose rows are still to be handed back
        public volatile ImHashMap<string, int> Addresses = ImHashMap<string, int>.Empty;
    }
}
