using Raven.Client.Documents;
using Raven.Client.Documents.Commands.Batches;
using Raven.Client.Documents.Operations;
using Raven.Client.Documents.Operations.Indexes;
using Raven.Client.Documents.Session;
using Shouldly;
using Wolverine;
using Wolverine.RavenDb.Internals;

namespace RavenDbTests;

/// <summary>
/// The inbox ownership clocks run on the RavenDB server's clock, as the relational stores' stale clocks run on the
/// database's clock (GH-6823), so no host's application clock decides when a live node's message is released
/// </summary>
[Collection("raven")]
public class inbox_stale_recovery_server_clock(DatabaseFixture fixture)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static Envelope owned(int owner = 42) => new()
    {
        OwnerId = owner, Status = EnvelopeStatus.Incoming, Destination = new Uri("local://probe/"),
        MessageType = "probe", Data = [1, 2, 3]
    };

    private static RavenDbMessageStore inbox(IDocumentStore store, TimeSpan skew)
    {
        var options = new WolverineOptions();
        options.Durability.InboxStaleTime = TimeSpan.FromHours(1);
        options.Durability.Clock = new SkewedClock(skew);
        return new RavenDbMessageStore(store, options);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(-3)]
    public async Task a_skewed_application_clock_neither_releases_early_nor_breaks_heartbeats(int skewHours)
    {
        using var store = fixture.StartRavenStore();

        // One host on time and one whose clock is off by hours, against the same database
        var onTime = inbox(store, TimeSpan.Zero);
        var skewed = inbox(store, TimeSpan.FromHours(skewHours));
        await onTime.Admin.MigrateAsync();

        // Stored by each host, and claimed by each host
        var storedOnTime = owned();
        var storedSkewed = owned();
        await onTime.StoreIncomingAsync(storedOnTime);
        await skewed.StoreIncomingAsync(storedSkewed);
        var claimOnTime = owned(0);
        var claimSkewed = owned(0);
        await onTime.StoreIncomingAsync([claimOnTime, claimSkewed]);
        (await onTime.TryClaimIncomingAsync(42, [claimOnTime])).Count.ShouldBe(1);
        (await skewed.TryClaimIncomingAsync(42, [claimSkewed])).Count.ShouldBe(1);

        var all = new[] { storedOnTime, storedSkewed, claimOnTime, claimSkewed };
        var ids = all.Select(onTime.IdentityFor).ToArray();

        // Neither host's sweep releases a message held for seconds, whichever clock it reads
        await settle(store);
        await onTime.ReleaseStaleIncomingAsync(Token);
        await skewed.ReleaseStaleIncomingAsync(Token);
        await assertOwned(store, ids);
        await assertClocksStartedNow(store, ids);

        // Held for 50 minutes on the server's clock: a heartbeat from either host restarts the clock
        await backdate(store, ids, TimeSpan.FromMinutes(50));
        await onTime.RestartStaleClockAsync(42, [storedOnTime, claimOnTime]);
        await skewed.RestartStaleClockAsync(42, [storedSkewed, claimSkewed]);
        await assertClocksStartedNow(store, ids);

        await settle(store);
        await onTime.ReleaseStaleIncomingAsync(Token);
        await skewed.ReleaseStaleIncomingAsync(Token);
        await assertOwned(store, ids);

        // A durability pass reading either clock leaves them alone too
        (await skewed.CountRecoverableIncomingAsync(DateTimeOffset.UtcNow.AddHours(skewHours), [], Token)).ShouldBe(0);
        (await skewed.LoadRecoverableIncomingAsync(DateTimeOffset.UtcNow.AddHours(skewHours), [], 10, Token))
            .ShouldBeEmpty();

        // Over an hour on the server's clock is stale for both hosts' sweeps
        await backdate(store, ids, TimeSpan.FromMinutes(61));
        await settle(store);
        await skewed.ReleaseStaleIncomingAsync(Token);
        using var session = store.OpenAsyncSession();
        var rows = await session.LoadAsync<IncomingMessage>(ids, Token);
        rows.Values.ShouldAllBe(x => x.OwnerId == 0 && x.LastOwnershipAt == null);
    }

    private static async Task assertClocksStartedNow(IDocumentStore store, string[] ids)
    {
        // The embedded server runs on this machine, so its clock is this process's real clock
        using var session = store.OpenAsyncSession(new SessionOptions { NoCaching = true });
        var rows = await session.LoadAsync<IncomingMessage>(ids, Token);
        foreach (var row in rows.Values)
        {
            row.LastOwnershipAt.ShouldNotBeNull();
            row.LastOwnershipAt.Value.ShouldBeInRange(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow);
        }
    }

    private static async Task assertOwned(IDocumentStore store, string[] ids)
    {
        using var session = store.OpenAsyncSession(new SessionOptions { NoCaching = true });
        var rows = await session.LoadAsync<IncomingMessage>(ids, Token);
        rows.Values.ShouldAllBe(x => x.OwnerId == 42 && x.LastOwnershipAt != null);
    }

    /// <summary>
    /// Age the ownership clocks on the server's own clock: the embedded server's clock can't be faked
    /// </summary>
    internal static async Task backdate(IDocumentStore store, IEnumerable<string> ids, TimeSpan age)
    {
        using var session = store.OpenAsyncSession();
        foreach (var id in ids)
        {
            session.Advanced.Defer(new PatchCommandData(id, null, new PatchRequest
            {
                Script = """
                    if (this.LastOwnershipAt)
                        this.LastOwnershipAt = new Date(Date.now() - args.age).toISOString().substring(0, 23) + '0000+00:00';
                    """,
                Values = { ["age"] = age.TotalMilliseconds }
            }));
        }

        await session.SaveChangesAsync(Token);
    }

    /// <summary>
    /// The sweep's index query doesn't wait for the index, so wait for every index, after warming the query an
    /// auto index would serve
    /// </summary>
    internal static async Task settle(IDocumentStore store)
    {
        using (var session = store.OpenAsyncSession())
        {
            var cutoff = DateTimeOffset.UtcNow;
            await session.Query<IncomingMessage>().Customize(x => x.WaitForNonStaleResults())
                .Where(x => x.Status == EnvelopeStatus.Incoming && x.OwnerId != 0 &&
                            x.LastOwnershipAt != null && x.LastOwnershipAt <= cutoff)
                .OrderBy(x => x.LastOwnershipAt).ThenBy(x => x.Id).ToListAsync(Token);
        }

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        while ((await store.Maintenance.SendAsync(new GetIndexesStatisticsOperation(), Token)).Any(x => x.IsStale))
        {
            await Task.Delay(25, timeout.Token);
        }
    }
}

public class SkewedClock(TimeSpan skew) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + skew;
}
