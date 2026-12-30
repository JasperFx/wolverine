using System.Globalization;
using Microsoft.Extensions.Logging;
using Raven.Client;
using Raven.Client.Documents;
using Raven.Client.Documents.Commands.Batches;
using Raven.Client.Documents.Linq;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Operations.Indexes;
using Raven.Client.Documents.Queries;
using Raven.Client.Documents.Session;
using Raven.Client.Exceptions;
using Raven.Client.Exceptions.Security;
using Wolverine.Persistence.Durability;
using Wolverine.Transports;

namespace Wolverine.RavenDb.Internals;

public partial class RavenDbMessageStore : IMessageInboxHeartbeat
{
    private int ownershipBatchSize => Math.Clamp(_options.Durability.RecoveryBatchSize, 1, 256);

    /// <summary>
    /// Ownership clocks are written and compared on the RavenDB server's clock, as the relational stores write and
    /// compare their stale clocks on the database's clock (GH-6823). On each host's application clock, a host whose
    /// clock ran ahead released messages that other nodes were still handling, and a host whose clock ran behind
    /// started every clock it wrote already old. <c>serverNow()</c> writes the format the client writes for a
    /// <see cref="DateTimeOffset" />, so documents stamped either way index, sort and deserialize alike.
    /// <c>clockMs()</c> reads either back as milliseconds
    /// </summary>
    internal const string ServerClockFunctions = """
        function serverNow() { return new Date().toISOString().substring(0, 23) + '0000+00:00'; }
        function clockMs(value) {
            if (!value) return NaN;
            return Date.parse(value.length === 33 ? value.substring(0, 23) + value.substring(27) : value);
        }

        """;

    private bool matches(IAsyncDocumentSession session, IncomingMessage document, Envelope envelope)
    {
        return document.EnvelopeId == envelope.Id && document.ReceivedAt == envelope.Destination &&
               document.Id.Equals(IdentityFor(envelope), StringComparison.OrdinalIgnoreCase) &&
               session.Advanced.GetMetadataFor(document).GetString(Constants.Documents.Metadata.Collection) ==
               _store.Conventions.GetCollectionName(typeof(IncomingMessage));
    }

    private object incomingStatus => _store.Conventions.SaveEnumsAsIntegers
        ? (int)EnvelopeStatus.Incoming
        : nameof(EnvelopeStatus.Incoming);

    /// <summary>
    /// An owned <see cref="IncomingMessage" /> is built with a placeholder ownership clock from the application's
    /// clock. Its first save replaces that with the server's clock: RavenDB runs a session's own puts before the
    /// commands deferred to it, all in one transaction, and lets <c>OnBeforeStore</c> defer a command against the
    /// document it is about to put. So a handler that stages a child long before it saves is not charged for the
    /// wait. Once saved, the document has a change vector and later saves leave its clock alone. RavenDB hands the
    /// patched document back to the session that tracks it, so a later save of the same session writes the server's
    /// clock back rather than the placeholder
    /// </summary>
    internal static void StartOwnershipClockOnSave(IAsyncDocumentSession session)
    {
        // A static handler, so subscribing again for each document a session stores leaves one subscription
        session.Advanced.OnBeforeStore -= startOwnershipClock;
        session.Advanced.OnBeforeStore += startOwnershipClock;
    }

    private static void startOwnershipClock(object? sender, BeforeStoreEventArgs args)
    {
        if (args.Entity is not IncomingMessage { LastOwnershipAt: not null } child ||
            !string.IsNullOrEmpty(args.Session.GetChangeVectorFor(child))) return;

        args.Session.Defer(new PatchCommandData(args.DocumentId, null, new PatchRequest
        {
            Script = ServerClockFunctions + "if (this.OwnerId !== 0 && this.LastOwnershipAt) this.LastOwnershipAt = serverNow();"
        }));
    }

    // One conditional patch per distinct document, one request per batch. A heartbeat cannot
    // take ownership or undo a concurrent completion or release.
    public async Task RestartStaleClockAsync(int ownerId, IReadOnlyList<Envelope> envelopes)
    {
        if (ownerId == TransportConstants.AnyNode || !_options.Durability.InboxStaleTime.HasValue) return;

        var token = _options.Durability.Cancellation;
        foreach (var page in envelopes.DistinctBy(IdentityFor, StringComparer.OrdinalIgnoreCase).Chunk(ownershipBatchSize))
        {
            using var session = _store.OpenAsyncSession();
            foreach (var envelope in page)
            {
                session.Advanced.Defer(ownershipPatch(envelope, ownerId, heartbeat: true));
            }

            await session.SaveChangesAsync(token);
        }
    }

    private PatchCommandData ownershipPatch(Envelope envelope, int owner, bool heartbeat = false, int? onlyFrom = null)
    {
        return new PatchCommandData(IdentityFor(envelope), null, new PatchRequest
        {
            Script = ServerClockFunctions + """
                if (this["@metadata"]["@collection"] !== args.collection ||
                    this.EnvelopeId !== args.id || this.ReceivedAt !== args.destination ||
                    this.Status !== args.incoming) return;
                if (args.heartbeat && this.OwnerId !== args.owner) return;
                if (args.onlyFrom !== null && this.OwnerId !== args.onlyFrom) return;
                this.OwnerId = args.owner;
                this.LastOwnershipAt = args.owner === 0 ? null : serverNow();
                """,
            Values =
            {
                ["collection"] = _store.Conventions.GetCollectionName(typeof(IncomingMessage)),
                ["incoming"] = incomingStatus,
                ["id"] = envelope.Id.ToString(),
                ["destination"] = envelope.Destination?.ToString(),
                ["heartbeat"] = heartbeat,
                ["onlyFrom"] = onlyFrom,
                ["owner"] = owner
            }
        });
    }

    /// <summary>
    /// Take a document that was just loaded: a claim of an Incoming document, or the promotion of a due Scheduled one.
    /// Fenced by the change vector it was loaded with, so a document that changed since fails the whole batch with a
    /// <see cref="ConcurrencyException" />, as a put under optimistic concurrency did. A patch rather than a put, so
    /// the ownership clock starts on the server's clock
    /// </summary>
    private PatchCommandData takeOwnershipPatch(IAsyncDocumentSession session, IncomingMessage document, int owner)
    {
        return new PatchCommandData(document.Id, session.Advanced.GetChangeVectorFor(document), new PatchRequest
        {
            Script = ServerClockFunctions + """
                this.Status = args.incoming;
                this.OwnerId = args.owner;
                this.LastOwnershipAt = args.owner === 0 ? null : serverNow();
                """,
            Values =
            {
                ["incoming"] = incomingStatus,
                ["owner"] = owner
            }
        });
    }

    internal List<Envelope> TakeOwnership(IAsyncDocumentSession session, IEnumerable<IncomingMessage> documents, int owner)
    {
        var envelopes = new List<Envelope>();
        foreach (var document in documents)
        {
            // The tracked document stays as it was loaded: a put of it beside the patch would fail the save
            session.Advanced.Defer(takeOwnershipPatch(session, document, owner));
            var envelope = document.Read();
            envelope.Status = EnvelopeStatus.Incoming;
            envelope.OwnerId = owner;
            envelope.Store = this;
            envelopes.Add(envelope);
        }

        return envelopes;
    }

    internal record Ownership(string Id, Guid EnvelopeId, Uri? Destination, int Owner, DateTimeOffset? Clock);

    // Older than any ownership clock: a range from here matches every document with a clock, and none without
    private static readonly DateTimeOffset _noClock = new(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);

    internal class OwnershipClockReading
    {
        public DateTimeOffset? LastOwnershipAt { get; set; }
        public string? ServerNow { get; set; }
    }

    /// <summary>
    /// The stale cutoff on the server's clock: its current time less <paramref name="staleTime" />. RQL has no "now"
    /// of its own, but a JavaScript projection runs on the server, so the time comes back with the oldest owned clock,
    /// in one single-row query. Null when no owned Incoming document is old enough to be stale, so a poll with
    /// nothing to release makes just that query. The cutoff only picks candidates: the release patch decides again
    /// on the server's clock when it runs
    /// </summary>
    internal async Task<DateTimeOffset?> FindStaleCutoffAsync(TimeSpan staleTime, bool waitForNonStaleResults,
        CancellationToken token)
    {
        var index = await ownershipIndexAsync(token);
        using var session = _store.OpenAsyncSession(new SessionOptions { NoCaching = true });
        var query = session.Query<IncomingMessage>(index);
        if (waitForNonStaleResults) query = query.Customize(x => x.WaitForNonStaleResults());

        // A range on the clock, rather than "not null": a document without the field at all would match that and
        // sort first
        var oldest = await query
            .Where(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId != 0 && x.LastOwnershipAt > _noClock)
            .OrderBy(x => x.LastOwnershipAt)
            .Take(1)
            .Select(x => new OwnershipClockReading
            {
                LastOwnershipAt = x.LastOwnershipAt,
                ServerNow = RavenQuery.Raw<string>("new Date().toISOString()")
            })
            .FirstOrDefaultAsync(token);

        if (oldest?.ServerNow == null) return null;

        var cutoff = DateTimeOffset.Parse(oldest.ServerNow, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal) - staleTime;
        return oldest.LastOwnershipAt > cutoff ? null : cutoff;
    }

    internal async Task ReleaseStaleIncomingAsync(CancellationToken token)
    {
        if (_options.Durability.InboxStaleTime is not { } threshold) return;
        token.ThrowIfCancellationRequested();

        var cutoff = await FindStaleCutoffAsync(threshold, false, token);
        if (cutoff == null) return;

        // Project a bounded window before changing any rows. No offsets into a shrinking
        // result set, and a contested first batch cannot block the rest of the window.
        var pages = Math.Clamp(_options.Durability.DocumentStoreInboxRecoveryMaxPagesPerPass ?? 8, 1, 8);
        using var session = _store.OpenAsyncSession(new SessionOptions { NoCaching = true });
        var candidates = await session.Query<IncomingMessage>(await ownershipIndexAsync(token))
            .Where(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId != 0 &&
                        x.LastOwnershipAt != null && x.LastOwnershipAt <= cutoff)
            .OrderBy(x => x.LastOwnershipAt).ThenBy(x => x.Id)
            .Take(pages * ownershipBatchSize)
            .Select(x => new { x.Id, x.EnvelopeId, x.ReceivedAt, x.OwnerId, x.LastOwnershipAt })
            .ToListAsync(token);

        foreach (var page in candidates.Chunk(ownershipBatchSize))
        {
            var observed = page.Select(x => new Ownership(x.Id, x.EnvelopeId, x.ReceivedAt, x.OwnerId, x.LastOwnershipAt));
            try
            {
                await releaseAsync(_store, _store.Database, observed.ToArray(), threshold,
                    (row, candidate) => row.LastOwnershipAt == candidate.Clock && row.LastOwnershipAt <= cutoff, token);
            }
            catch (ConcurrencyException e)
            {
                _logger.LogWarning(e, "A RavenDB inbox release batch remained contested after three attempts");
            }
        }
    }

    // The index is only a hint. Check current documents by key and fence the write with
    // their change vectors. Never create missing documents or overwrite their payload. The patch
    // checks the clock again on the server's clock, so no application clock decides a release.
    private async Task releaseAsync(IDocumentStore store, string database, Ownership[] candidates, TimeSpan staleTime,
        Func<IncomingMessage, Ownership, bool> eligible, CancellationToken token)
    {
        for (var attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            using var session = store.OpenAsyncSession(new SessionOptions { Database = database, NoCaching = true });
            var current = await session.LoadAsync<IncomingMessage>(candidates.Select(x => x.Id), token);
            var pending = false;
            foreach (var candidate in candidates)
            {
                if (!current.TryGetValue(candidate.Id, out var row) || row == null ||
                    row.Status != EnvelopeStatus.Incoming || row.OwnerId == 0 || row.OwnerId != candidate.Owner ||
                    !matches(session, row, new Envelope { Id = candidate.EnvelopeId, Destination = candidate.Destination }) ||
                    !eligible(row, candidate)) continue;

                session.Advanced.Defer(new PatchCommandData(row.Id, session.Advanced.GetChangeVectorFor(row),
                    new PatchRequest
                    {
                        Script = ServerClockFunctions + """
                            var at = clockMs(this.LastOwnershipAt);
                            if (this.OwnerId === 0 || isNaN(at) || at > Date.now() - args.staleMs) return;
                            this.OwnerId = 0;
                            this.LastOwnershipAt = null;
                            """,
                        Values = { ["staleMs"] = staleTime.TotalMilliseconds }
                    }));
                pending = true;
            }

            if (!pending) return;
            try
            {
                await session.SaveChangesAsync(token);
                return;
            }
            catch (ConcurrencyException) when (attempt < 2)
            {
                // The whole batch was rejected. Skip the rows that moved on and retry the others.
            }
        }
    }

    private Task<string?>? _ownershipIndex;

    /// <summary>
    /// Deploys <see cref="IncomingMessagesByOwnership" /> as part of the store's storage
    /// </summary>
    internal Task DeployOwnershipIndexAsync()
    {
        var deploying = deployOwnershipIndexAsync();
        Volatile.Write(ref _ownershipIndex, deploying);
        return deploying;
    }

    // The index the ownership queries run against, deployed on first use when MigrateAsync() hasn't run, as with
    // AutoBuildMessageStorageOnStartup = None. Idempotent: RavenDB leaves an index with the same definition alone
    private Task<string?> ownershipIndexAsync(CancellationToken token)
    {
        var current = Volatile.Read(ref _ownershipIndex);
        if (current is not { IsFaulted: false, IsCanceled: false })
        {
            current = deployOwnershipIndexAsync();
            Volatile.Write(ref _ownershipIndex, current);
        }

        return current.WaitAsync(token);
    }

    private async Task<string?> deployOwnershipIndexAsync()
    {
        try
        {
            await new IncomingMessagesByOwnership().ExecuteAsync(_store, _store.Conventions, _store.Database);
            return IncomingMessagesByOwnership.Name;
        }
        catch (AuthorizationException e)
        {
            // Deploying a static index takes database admin access. An application with less still uses the index
            // when someone else deployed it, and falls back to RavenDB's auto index when nobody did
            if (await ownershipIndexExistsAsync()) return IncomingMessagesByOwnership.Name;

            _logger.LogWarning(e,
                "Unable to deploy the RavenDB index {Index}, so the inbox ownership queries use an auto index. Deploy it with database admin access: new IncomingMessagesByOwnership().ExecuteAsync(store)",
                IncomingMessagesByOwnership.Name);
            return null;
        }
    }

    private async Task<bool> ownershipIndexExistsAsync()
    {
        try
        {
            return await _store.Maintenance.SendAsync(new GetIndexOperation(IncomingMessagesByOwnership.Name)) != null;
        }
        catch (AuthorizationException)
        {
            return false;
        }
    }
}
