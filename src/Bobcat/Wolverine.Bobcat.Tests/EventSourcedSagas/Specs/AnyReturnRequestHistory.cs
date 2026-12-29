using Bobcat;
using Bobcat.Xunit;
using EventSourcedSagas.Fulfillment;
using EventSourcedSagas.Returns;
using JasperFx.Events;
using Wolverine;

namespace EventSourcedSagas.Specs;

// AnyHistory over the ReturnRequest saga, as AnyOrderFulfillmentHistory.cs does for OrderFulfillment. Each generated event
// stands for the message that would have recorded it, and the fold hands that message to the saga's own handler and
// applies what the handler returned through the saga's own Evolve(), so an event only joins a history when the saga itself
// would have recorded it. A refund the saga refuses (ReturnedItemsNotReceivedException) records nothing. No host: the
// histories are folded in memory
[BobcatFeature("Any return request history")]
public class any_return_request_history
{
    private static readonly Guid TheReturn = Guid.Parse("5f0c8f0e-6a55-4e4a-9d53-0d8a2c1f7b11");

    [BobcatSpec]
    public void a_return_is_never_refunded_before_its_items_arrive()
        => anyHistory()
            .Always("a return is never refunded before its items arrive",
                state => !state.Saga.IsRefunded || state.Saga.ItemsReceived);

    private static AnyHistoryOf<ReturnState> anyHistory()
        => AnyHistory.StartingWith<ReturnRequested>()
            .Including<ReturnedItemsReceived>()
            .Including<ReturnRefunded>()
            .Each<ReturnRequested, decimal>(x => x.Amount, random => random.Next(1, 500))
            .FoldedBy<ReturnState>(evolve)
            .Allowing((state, e) => state is null || (!state.Completed && decide(state, e).Any(x => x.GetType() == e.GetType())));

    public sealed record ReturnState(ReturnRequest Saga, bool Completed);

    // What the saga records for the message behind e. A copy for every event, so no history shares an instance with another
    private static List<object> decide(ReturnState? state, object e)
    {
        if (e is ReturnRequested requested)
        {
            return [ReturnRequest.Start(new RequestReturn(TheReturn, requested.OrderFulfillmentId, requested.Amount))];
        }

        var saga = copy(state!.Saga);
        try
        {
            return e switch
            {
                ReturnedItemsReceived => [saga.Handle(new ReceiveReturnedItems(saga.Id))],
                ReturnRefunded => saga.Handle(new RefundReturn(saga.Id), new PaymentLedger()).ToList(),
                _ => []
            };
        }
        catch (ReturnedItemsNotReceivedException)
        {
            // Refused: the saga records nothing for a refund before the items have arrived
            return [];
        }
    }

    private static ReturnState evolve(ReturnState? state, object e)
    {
        var recorded = decide(state, e);
        var saga = state == null ? new ReturnRequest() : copy(state.Saga);

        foreach (var @event in recorded)
        {
            switch (@event)
            {
                case ReturnRequested requested:
                    saga.Evolve(new Event<ReturnRequested>(requested) { StreamId = TheReturn });
                    break;
                case ReturnedItemsReceived received:
                    saga.Evolve(new Event<ReturnedItemsReceived>(received) { StreamId = TheReturn });
                    break;
                case ReturnRefunded refunded:
                    saga.Evolve(new Event<ReturnRefunded>(refunded) { StreamId = TheReturn });
                    break;
            }
        }

        return new ReturnState(saga, (state?.Completed ?? false) || recorded.OfType<SagaCompleted>().Any());
    }

    private static ReturnRequest copy(ReturnRequest saga) => new()
    {
        Id = saga.Id,
        OrderFulfillmentId = saga.OrderFulfillmentId,
        Amount = saga.Amount,
        ItemsReceived = saga.ItemsReceived,
        IsRefunded = saga.IsRefunded,
        AbandonedBecause = saga.AbandonedBecause
    };
}
