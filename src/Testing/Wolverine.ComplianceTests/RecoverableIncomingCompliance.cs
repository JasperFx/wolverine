using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.ComplianceTests;

/// <summary>
/// GH-6894. What a <see cref="DurabilityMode.ServerlessWithOutbox" /> durability pass recovers from the inbox: the
/// Incoming rows owned by any node, and the Incoming rows a node claimed whose stale clock
/// (<see cref="DurabilitySettings.InboxStaleTime" />) has run out, and nothing else. The relational stores read the two
/// halves through separate indexes since GH-6894, so the same rows have to come back as before, a page at a time,
/// with the count agreeing.
/// </summary>
/// <remarks>
/// The host a subclass builds must run <see cref="DurabilityMode.ServerlessWithOutbox" /> (so InboxStaleTime is set,
/// and no durability agent touches the rows) against a clean message store.
/// </remarks>
public abstract class RecoverableIncomingCompliance : IAsyncLifetime
{
    private const int ClaimingNode = 5;

    protected IHost theHost = null!;
    protected IMessageStore theStore = null!;
    private IDurabilityPassInboxSource theSource = null!;

    // Recoverable: unowned and Incoming, or owned, Incoming and stale
    private readonly List<Guid> theUnowned = [];
    private readonly List<Guid> theStaleOwned = [];

    // Not recoverable: owned and still fresh (in flight), handled, scheduled
    private readonly List<Guid> theOthers = [];

    public abstract Task<IHost> BuildCleanHost();

    /// <summary>
    /// Move the envelope's inbox <c>timestamp</c> back by <paramref name="age" />, as if it had been written then
    /// </summary>
    public abstract Task BackdateAsync(Envelope envelope, TimeSpan age);

    public async ValueTask InitializeAsync()
    {
        theHost = await BuildCleanHost();
        await theHost.ResetResourceState();

        theStore = theHost.GetRuntime().Storage;
        theSource = (IDurabilityPassInboxSource)theStore;
        theHost.GetRuntime().Options.Durability.InboxStaleTime.ShouldNotBeNull();

        var stale = theHost.GetRuntime().Options.Durability.InboxStaleTime!.Value.Add(1.Hours());

        for (var i = 0; i < 12; i++)
        {
            theUnowned.Add((await storeAsync(EnvelopeStatus.Incoming, TransportConstants.AnyNode)).Id);
        }

        for (var i = 0; i < 9; i++)
        {
            var envelope = await storeAsync(EnvelopeStatus.Incoming, ClaimingNode);
            await BackdateAsync(envelope, stale);
            theStaleOwned.Add(envelope.Id);
        }

        // In flight on a live node: owned, and its stale clock has not run out
        for (var i = 0; i < 4; i++)
        {
            theOthers.Add((await storeAsync(EnvelopeStatus.Incoming, ClaimingNode)).Id);
        }

        // Handled long ago, and scheduled rows whatever their owner and age
        for (var i = 0; i < 3; i++)
        {
            var handled = await storeAsync(EnvelopeStatus.Handled, TransportConstants.AnyNode);
            await BackdateAsync(handled, stale);
            theOthers.Add(handled.Id);

            var scheduled = await storeAsync(EnvelopeStatus.Scheduled, ClaimingNode);
            await BackdateAsync(scheduled, stale);
            theOthers.Add(scheduled.Id);

            theOthers.Add((await storeAsync(EnvelopeStatus.Scheduled, TransportConstants.AnyNode)).Id);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private async Task<Envelope> storeAsync(EnvelopeStatus status, int ownerId)
    {
        var envelope = ObjectMother.Envelope();
        envelope.Status = status;
        envelope.OwnerId = ownerId;
        if (status == EnvelopeStatus.Scheduled)
        {
            envelope.ScheduledTime = DateTimeOffset.UtcNow.Add(1.Hours());
        }

        await theStore.Inbox.StoreIncomingAsync(envelope);
        return envelope;
    }

    private IEnumerable<Guid> theRecoverable => theUnowned.Concat(theStaleOwned);

    // Only its HasValue matters to a relational store, which computes the cutoff on its database's clock (GH-6823)
    private static DateTimeOffset? staleBefore => DateTimeOffset.UtcNow;

    [Fact]
    public async Task the_unowned_and_the_stale_owned_incoming_rows_are_recoverable_and_nothing_else()
    {
        (await theSource.CountRecoverableIncomingAsync(staleBefore, [], CancellationToken.None))
            .ShouldBe(theRecoverable.Count());

        var all = await theSource.LoadRecoverableIncomingAsync(staleBefore, [], 1000, CancellationToken.None);

        all.Select(x => x.Id).OrderBy(x => x).ShouldBe(theRecoverable.OrderBy(x => x));
        all.ShouldAllBe(x => x.Status == EnvelopeStatus.Incoming);
    }

    [Fact]
    public async Task paging_through_the_recoverable_rows_takes_each_once()
    {
        var taken = new List<Guid>();

        while (true)
        {
            var page = await theSource.LoadRecoverableIncomingAsync(staleBefore, [], 5, CancellationToken.None);
            if (page.Count == 0) break;

            page.Count.ShouldBeLessThanOrEqualTo(5);
            page.Select(x => x.Id).Intersect(taken).ShouldBeEmpty();
            taken.AddRange(page.Select(x => x.Id));

            // What the recovery step does with a page once it has run it
            await theStore.Inbox.MarkIncomingEnvelopeAsHandledAsync(page);

            (await theSource.CountRecoverableIncomingAsync(staleBefore, [], CancellationToken.None))
                .ShouldBe(theRecoverable.Count() - taken.Count);

            taken.Count.ShouldBeLessThanOrEqualTo(theRecoverable.Count(), "the pages never ran dry");
        }

        taken.OrderBy(x => x).ShouldBe(theRecoverable.OrderBy(x => x));
    }

    [Fact]
    public async Task excluded_rows_are_skipped_in_both_halves()
    {
        Guid[] excluded = [theUnowned[0], theUnowned[1], theStaleOwned[0], theStaleOwned[1]];

        (await theSource.CountRecoverableIncomingAsync(staleBefore, excluded, CancellationToken.None))
            .ShouldBe(theRecoverable.Count() - excluded.Length);

        var all = await theSource.LoadRecoverableIncomingAsync(staleBefore, excluded, 1000, CancellationToken.None);
        all.Select(x => x.Id).OrderBy(x => x).ShouldBe(theRecoverable.Except(excluded).OrderBy(x => x));
    }

    [Fact]
    public async Task without_a_stale_cutoff_only_the_unowned_rows_are_recoverable()
    {
        (await theSource.CountRecoverableIncomingAsync(null, [], CancellationToken.None))
            .ShouldBe(theUnowned.Count);

        var all = await theSource.LoadRecoverableIncomingAsync(null, [], 1000, CancellationToken.None);
        all.Select(x => x.Id).OrderBy(x => x).ShouldBe(theUnowned.OrderBy(x => x));
    }
}
