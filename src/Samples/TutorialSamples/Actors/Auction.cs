using System.Collections.Concurrent;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;

namespace TutorialSamples.Actors;

#region sample_auction_messages

public record OpenAuction(Guid AuctionId, string Item, decimal StartingPrice, DateTimeOffset ClosesAt);

public record PlaceBid(Guid AuctionId, string Bidder, decimal Amount);

// Number is this bid's place in line: the 1st, 2nd, 3rd... bid the auction handled
public record BidAccepted(Guid AuctionId, int Number, string Bidder, decimal Amount);
public record BidRejected(Guid AuctionId, string Bidder, decimal Amount, string Reason);

public record AuctionWon(Guid AuctionId, string Item, string Winner, decimal Amount);
public record AuctionExpired(Guid AuctionId, string Item);

// A reminder's message is always for the actor whose reminder it is, so it needs no id of its own
public record AuctionClosing;

#endregion

#region sample_auction_actor

// The name is part of every auction's identity, actor://auction/{id}, so it's
// spelled out here and doesn't change when the class is renamed
[Actor("auction")]
public class Auction : Actor
{
    public Guid Id { get; set; }

    public string Item { get; set; } = "";
    public decimal HighBid { get; set; }
    public string? HighBidder { get; set; }
    public int Bids { get; set; }

    // Declares the reminder this method schedules, so saga-flow and describe-event-model can see it
    [Schedules(typeof(AuctionClosing), Reminder = "close")]
    public static Auction Start(OpenAuction command)
    {
        var auction = new Auction
        {
            Id = command.AuctionId,
            Item = command.Item,
            HighBid = command.StartingPrice
        };

        // Wake this auction up when it's over. The reminder is saved in the
        // same transaction as the auction itself
        auction.ScheduleReminder("close", new AuctionClosing(), command.ClosesAt);

        return auction;
    }

    // Bids for one auction run strictly one at a time, in the order they arrived,
    // so there's no race between "read the high bid" and "write the new one"
    public object Handle(PlaceBid bid)
    {
        Bids++;

        if (bid.Amount <= HighBid)
        {
            return new BidRejected(Id, bid.Bidder, bid.Amount, $"The high bid is {HighBid:N2}");
        }

        HighBid = bid.Amount;
        HighBidder = bid.Bidder;

        return new BidAccepted(Id, Bids, bid.Bidder, bid.Amount);
    }

    public object Handle(AuctionClosing closing)
    {
        // The auction is over. Completing an actor removes its reminders too
        MarkCompleted();

        return HighBidder is null
            ? new AuctionExpired(Id, Item)
            : new AuctionWon(Id, Item, HighBidder, HighBid);
    }

    // A bid for an auction that's already over, or never existed
    public static BidRejected NotFound(PlaceBid bid)
        => new(bid.AuctionId, bid.Bidder, bid.Amount, "The auction is closed");
}

#endregion

// Stands in for whatever tells the bidders
public static class AuctionNotificationsHandler
{
    public static readonly ConcurrentBag<object> Sent = [];

    public static void Handle(BidAccepted message) => Sent.Add(message);
    public static void Handle(BidRejected message) => Sent.Add(message);
    public static void Handle(AuctionWon message) => Sent.Add(message);
    public static void Handle(AuctionExpired message) => Sent.Add(message);
}
