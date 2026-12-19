using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Xunit;

namespace TutorialSamples.Actors;

public class actors_tutorial : IAsyncLifetime
{
    private static readonly DateTimeOffset Noon = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider theClock = new(Noon);
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var connectionString = Servers.PostgresConnectionString;

        var builder = Host.CreateApplicationBuilder(["--environment=Development"]);

        // Reminders run on the application's clock, so a test can move it
        builder.Services.AddSingleton<TimeProvider>(theClock);

        #region sample_auction_bootstrapping

        builder.UseWolverine(opts =>
        {
            // The actors' state, the registry of actors and their reminders all live
            // in the database, and in this application so do the slot queues
            opts.PersistMessagesWithPostgresql(connectionString, "auctions")
                .EnableMessageTransport(x => x.AutoProvision());

            opts.UseActors(actors =>
            {
                // Four slots. Each slot is owned by exactly one node at a time,
                // and every auction lives in one slot
                actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("auctions", 4));
            });
        });

        #endregion

        builder.Services.ConfigureWolverine(opts =>
        {
            opts.OnlyDiscover("TutorialSamples.Actors");

            // The test plays the reminders itself
            opts.UseActors(actors => actors.ReminderPollingTime = 1.Hours());
        });

        builder.Services.AddResourceSetupOnStartup();

        theHost = builder.Build();
        await theHost.StartAsync();
        await theHost.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private Task<ITrackedSession> sendAsync(object message) => theHost.TrackActivity()
        .IncludeExternalTransports().Timeout(30.Seconds()).SendMessageAndWaitAsync(message);

    [Fact]
    public async Task bids_for_one_auction_are_handled_one_at_a_time()
    {
        var auctionId = Guid.NewGuid();
        await sendAsync(new OpenAuction(auctionId, "Kettle", 10m, Noon.AddHours(1)));

        #region sample_bidding_all_at_once

        // Fifty bidders at the same moment
        var session = await theHost.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .ExecuteAndWaitAsync((IMessageContext context) =>
            {
                var bids = Enumerable.Range(1, 50)
                    .Select(i => context.SendAsync(new PlaceBid(auctionId, $"bidder-{i}", 10m + i)).AsTask());

                return Task.WhenAll(bids);
            });

        // Every bid got an answer, with no retries and no locks
        var accepted = session.Executed.MessagesOf<BidAccepted>().OrderBy(x => x.Number).ToArray();
        var rejected = session.Executed.MessagesOf<BidRejected>().ToArray();
        (accepted.Length + rejected.Length).ShouldBe(50);

        // No two bids were ever handled at the same time: each accepted bid has its
        // own place in line, and beat the accepted bid before it
        accepted.Select(x => x.Number).ShouldBeUnique();
        accepted.Select(x => x.Amount).ShouldBe(accepted.Select(x => x.Amount).Order());
        accepted.Select(x => x.Amount).ShouldBeUnique();

        // And the highest bid is the last one accepted
        accepted.Last().ShouldBe(accepted.Last() with { Bidder = "bidder-50", Amount = 60m });

        #endregion
    }

    [Fact]
    public async Task the_registry_knows_every_auction()
    {
        var auctionId = Guid.NewGuid();
        var token = TestContext.Current.CancellationToken;

        #region sample_auction_registry

        var registry = theHost.Services.GetRequiredService<IActorRegistry>();

        // Open an auction through its own slot, and get its identity back
        var auction = await registry.StartAsync(
            new OpenAuction(auctionId, "Teapot", 5m, Noon.AddDays(1)), token: token);

        // actor://auction/{auctionId}
        var snapshot = await registry.FindAsync(auction, token);

        // Every open auction, a page at a time
        var open = await registry.QueryAsync(new ActorQuery { Alias = "auction", Status = ActorStatus.Active }, token);

        // What is this auction waiting for?
        var reminders = await registry.RemindersAsync(auction, token);

        #endregion

        auction.ShouldBe(new Uri($"actor://auction/{auctionId}"));
        // The registry row is written right after the auction's first commit
        for (var i = 0; i < 100 && snapshot == null; i++)
        {
            await Task.Delay(100.Milliseconds(), token);
            snapshot = await registry.FindAsync(auction, token);
        }

        snapshot!.Record.Status.ShouldBe(ActorStatus.Active);
        (await registry.RemindersAsync(auction, token)).Single().Name.ShouldBe("close");
    }

    #region sample_closing_an_auction_by_letting_time_pass

    [Fact]
    public async Task the_auction_closes_itself_when_its_time_is_up()
    {
        var auctionId = Guid.NewGuid();
        await sendAsync(new OpenAuction(auctionId, "Kettle", 10m, Noon.AddHours(1)));
        var session = await sendAsync(new PlaceBid(auctionId, "Marge", 25m));

        // 59 minutes later, nothing has happened
        session = await session.PlayScheduledMessagesAsync(advanceBy: 59.Minutes());
        session.Executed.MessagesOf<AuctionWon>().ShouldBeEmpty();

        // And on the hour the reminder fires
        session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Minutes());
        session.Executed.SingleMessage<AuctionWon>()
            .ShouldBe(new AuctionWon(auctionId, "Kettle", "Marge", 25m));

        // A late bid finds no auction
        session = await sendAsync(new PlaceBid(auctionId, "Homer", 30m));
        session.Executed.SingleMessage<BidRejected>().Reason.ShouldBe("The auction is closed");
    }

    #endregion
}
