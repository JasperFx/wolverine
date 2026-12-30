using System.Collections.Concurrent;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;

// A namespace of its own: ActorSpecHost takes every actor in ActorTests.Specs, and only TwoOwnersSpecHost has the handler
// for an auction's AuctionClosed
namespace ActorTests.Specs.TwoOwners;

public record OpenAuction([property: SagaIdentity] Guid AuctionId, int ClosesInSeconds = 3600);

public record PlaceBid([property: SagaIdentity] Guid AuctionId, decimal Amount);

public record WithdrawAuction([property: SagaIdentity] Guid AuctionId);

// Reminder messages
public class CheckAuction;

public class LastCall;

public class CloseAuction;

/// <summary>Announced by the message that closes an auction, when its transaction commits</summary>
public record AuctionClosed(Guid AuctionId);

/// <summary>Tells the highest bidder of an auction that was withdrawn, when its transaction commits</summary>
public record AuctionWithdrawn(Guid AuctionId, decimal HighestBid);

/// <summary>
///     One auction. It is checked every minute, and it closes on a one-time reminder, which completes it. A one-time
///     reminder can make its last call before that
/// </summary>
[WolverineIgnore]
[Actor("auction")]
[ActorReminder("check", typeof(CheckAuction), IntervalSeconds = 60)]
public class Auction : Actor
{
    public Guid Id { get; set; }
    public decimal HighestBid { get; set; }
    public int Checks { get; set; }
    public int LastCalls { get; set; }

    public static Auction Start(OpenAuction command, TimeProvider time)
    {
        var auction = new Auction { Id = command.AuctionId };
        auction.ScheduleReminder("close", new CloseAuction(), time.GetUtcNow().AddSeconds(command.ClosesInSeconds));
        return auction;
    }

    public void Handle(PlaceBid bid) => HighestBid = Math.Max(HighestBid, bid.Amount);

    // The auction is over, or never was
    public static void NotFound(PlaceBid bid) => AuctionAnnouncements.RefusedBids[bid.AuctionId] = bid.Amount;

    public void Handle(CheckAuction check) => Checks++;

    public void Handle(LastCall call) => LastCalls++;

    public AuctionClosed Handle(CloseAuction close)
    {
        MarkCompleted();
        return new AuctionClosed(Id);
    }

    public AuctionWithdrawn Handle(WithdrawAuction command)
    {
        MarkCompleted();
        return new AuctionWithdrawn(Id, HighestBid);
    }
}

[WolverineIgnore]
public static class AuctionAnnouncements
{
    public static readonly ConcurrentDictionary<Guid, int> Made = new();
    public static readonly ConcurrentDictionary<Guid, decimal> Withdrawn = new();
    public static readonly ConcurrentDictionary<Guid, decimal> RefusedBids = new();

    public static void Handle(AuctionClosed closed) => Made.AddOrUpdate(closed.AuctionId, 1, (_, n) => n + 1);

    public static void Handle(AuctionWithdrawn withdrawn) => Withdrawn[withdrawn.AuctionId] = withdrawn.HighestBid;
}

/// <summary>The application of the specifications about an actor's reminders while two nodes own its slot</summary>
public class TwoOwnersSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_two_owners";

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType<Auction>().IncludeType(typeof(AuctionAnnouncements));
        opts.AddSagaType<Auction>();

        // In order, so an announcement sent after another one is handled after it
        opts.LocalQueueFor<AuctionClosed>().Sequential();
    }
}
