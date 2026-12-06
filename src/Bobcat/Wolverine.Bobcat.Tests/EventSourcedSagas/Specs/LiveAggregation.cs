using Bobcat.Xunit;
using Bobcat;
using EventSourcedSagas.Fulfillment;
using JasperFx.Events.Projections;

namespace EventSourcedSagas.Specs;

// GH-5415: Wolverine registers each event-sourced saga as an Inline snapshot, but an application's own registration wins:
// Live works, but the saga explorer can then only open one at a time.

[BobcatFeature("An event-sourced saga the application registers as a Live aggregation")]
[Collection(nameof(LiveFulfillmentCollection))]
public class a_live_aggregation(LiveFulfillmentServices services) : EventSourcedSagaSpec(services)
{
    [BobcatSpec(typeof(PaymentReceived))]
    public async Task a_live_saga_still_works_and_the_saga_explorer_opens_it_but_cannot_search()
    {
        await GivenEvents<OrderFulfillment>(OrderFulfillmentId, Started());

        await WhenReceived(new PaymentReceived(OrderFulfillmentId, 100m));

        ThenEvents(new PaymentConfirmed(100m));
        await ThenTheSagaIsKeptAs<OrderFulfillment>(ProjectionLifecycle.Live);
        await ThenAggregate<OrderFulfillment>(OrderFulfillmentId, Specify<OrderFulfillment>().With(x => x.IsPaid, true));
        await ThenTheSagaExplorerShows<OrderFulfillment>(OrderFulfillmentId, Specify<OrderFulfillment>().With(x => x.IsPaid, true));
        ThenTheSagaExplorerCanSearch<OrderFulfillment>(can: false);
    }
}
