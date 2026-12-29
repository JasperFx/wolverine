using Bobcat;
using Bobcat.Xunit;
using EventSourcedSagas.GiftCards;

namespace EventSourcedSagas.Specs;

// GH-7069. Bobcat 1.6's AnyHistory: a rule of the gift card saga that holds for any history of its events, folded by the
// saga's own Apply methods, rather than for one history somebody thought of. No host: the histories are folded in memory
[BobcatFeature("Any gift card history")]
public class any_gift_card_history
{
    // A redemption the saga's handler would accept: never more than the balance
    [BobcatSpec]
    public void a_gift_card_is_never_redeemed_below_zero()
        => AnyHistory.StartingWith<GiftCardIssued>()
            .Including<GiftCardRedeemed>()
            .Each<GiftCardIssued, decimal>(x => x.Amount, random => random.Next(1, 500))
            .Each<GiftCardRedeemed, decimal>(x => x.Amount, random => random.Next(1, 100))
            .FoldedBy<GiftCard>(evolve)
            .Allowing((card, e) => e is not GiftCardRedeemed redeemed || redeemed.Amount <= card.Balance)
            .Always("the balance never goes below zero", card => card.Balance >= 0);

    // A copy for every event, through the saga's own Apply methods, so no history shares an instance with another
    private static GiftCard? evolve(GiftCard? card, object e)
    {
        var next = new GiftCard { Id = card?.Id ?? Guid.Empty, Balance = card?.Balance ?? 0 };
        switch (e)
        {
            case GiftCardIssued issued:
                next.Apply(issued);
                break;
            case GiftCardRedeemed redeemed:
                next.Apply(redeemed);
                break;
        }

        return next;
    }
}
