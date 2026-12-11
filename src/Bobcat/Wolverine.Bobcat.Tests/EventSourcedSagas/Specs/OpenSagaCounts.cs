using EventSourcedSagas.Fulfillment;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;

namespace EventSourcedSagas.Specs;

// GH-6426: an event-sourced saga kept by Wolverine's Inline snapshot is counted by its snapshot documents, open ones
// only. Counted by difference, so fulfillments other specifications left behind never change the answer. Run on Marten,
// Polecat and Fisher by the classes below
public abstract class counting_open_event_sourced_sagas_6426(FulfillmentServices services) : IAsyncLifetime
{
    private const string Reason = "counted, then ended by an operator";

    private static readonly string OrderFulfillmentName = typeof(OrderFulfillment).FullName!;

    public async ValueTask InitializeAsync() => await services.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private ISagaStoreDiagnostics sagas => services.Host.GetRuntime().SagaStorage;

    private Task<long> countAsync()
        => sagas.CountSagasAsync(OrderFulfillmentName, null, TestContext.Current.CancellationToken);

    [Fact]
    public void counts_are_offered()
    {
        sagas.SupportsSagaCounts(OrderFulfillmentName).ShouldBeTrue();
    }

    [Fact]
    public async Task the_count_follows_starting_and_completing_the_saga()
    {
        var before = await countAsync();

        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await services.Host.InvokeMessageAndWaitAsync(new StartOrderFulfillment(first, Guid.NewGuid(), 100m));
        await services.Host.InvokeMessageAndWaitAsync(new StartOrderFulfillment(second, Guid.NewGuid(), 50m));

        (await countAsync() - before).ShouldBe(2);

        // Completed by its SagaCompleted event: the snapshot stays, but is no longer open
        await sagas.CompleteSagaAsync(OrderFulfillmentName, first, Reason, TestContext.Current.CancellationToken);

        (await countAsync() - before).ShouldBe(1);
    }
}

[Collection(nameof(FulfillmentCollection))]
public class counting_open_event_sourced_sagas_on_marten_6426(InlineFulfillmentServices services)
    : counting_open_event_sourced_sagas_6426(services);

[Collection(nameof(PolecatFulfillmentCollection))]
public class counting_open_event_sourced_sagas_on_polecat_6426(PolecatFulfillmentServices services)
    : counting_open_event_sourced_sagas_6426(services);

[Collection(nameof(FisherFulfillmentCollection))]
public class counting_open_event_sourced_sagas_on_fisher_6426(FisherFulfillmentServices services)
    : counting_open_event_sourced_sagas_6426(services);

// GH-6426: a saga the application keeps Live has no snapshot documents, so it cannot be counted, and says so rather than
// answering zero
[Collection(nameof(LiveFulfillmentCollection))]
public class counting_live_event_sourced_sagas_6426(LiveFulfillmentServices services)
{
    private static readonly string OrderFulfillmentName = typeof(OrderFulfillment).FullName!;

    [Fact]
    public async Task a_live_saga_cannot_be_counted()
    {
        var sagas = services.Host.GetRuntime().SagaStorage;

        sagas.SupportsSagaCounts(OrderFulfillmentName).ShouldBeFalse();

        await Should.ThrowAsync<NotSupportedException>(() =>
            sagas.CountSagasAsync(OrderFulfillmentName, null, TestContext.Current.CancellationToken));
    }
}
