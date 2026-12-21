using JasperFx;
using Wolverine;
using Wolverine.Actors;

namespace TutorialSamples.Actors.Tenants;

#region sample_tenanted_lot_actor

public record OpenLot(string LotId, decimal StartingPrice);

public record BidOnLot(string LotId, string Bidder, decimal Amount);

// Every auction house numbers its own lots, so "lot-1" exists in each of them.
// IRevisioned turns on Marten's version check for the Version every saga already
// has. Wolverine refuses a Marten, Polecat or Fisher document actor without it
[Actor("lot")]
public class Lot : Actor, IRevisioned
{
    public string Id { get; set; } = "";

    public decimal HighBid { get; set; }
    public string? HighBidder { get; set; }

    public static Lot Start(OpenLot command)
        => new() { Id = command.LotId, HighBid = command.StartingPrice };

    public void Handle(BidOnLot bid)
    {
        if (bid.Amount <= HighBid) return;

        HighBid = bid.Amount;
        HighBidder = bid.Bidder;
    }
}

#endregion
