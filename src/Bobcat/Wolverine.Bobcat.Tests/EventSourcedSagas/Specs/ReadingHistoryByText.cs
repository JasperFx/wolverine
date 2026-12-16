using EventSourcedSagas.Fulfillment;
using EventSourcedSagas.Mistakes;
using JasperFx.Descriptors;
using Wolverine;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;

namespace EventSourcedSagas.Specs;

// GH-6701: CritterWatch hands an event-sourced saga's identity to the history and point-in-time reads as text. A Guid-keyed
// saga's stream was then read through the store's string overload, which a store keyed by Guid refuses ("configured for
// Guid stream identity"). The identity is coerced to the saga's id type first, as the document reads already did, for a
// Guid id and for a strong-typed id over a Guid alike. Run on Marten (Inline and Live), Polecat and Fisher by the classes
// below.
public abstract class reading_an_event_sourced_sagas_history_by_its_identity_as_text_6701(FulfillmentServices services)
    : IAsyncLifetime
{
    private static readonly string OrderFulfillmentName = typeof(OrderFulfillment).FullName!;

    private static readonly string ParcelName = typeof(Parcel).FullName!;

    private Guid FulfillmentId { get; } = Guid.NewGuid();

    private ParcelId ParcelId { get; } = new(Guid.NewGuid());

    public async ValueTask InitializeAsync() => await services.ResetAsync();

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private ISagaHistoryDiagnostics history => (ISagaHistoryDiagnostics)services.Host.GetRuntime().SagaStorage;

    private static CancellationToken ct => TestContext.Current.CancellationToken;

    // Started, then paid in a second message, so the stream has two events recorded at different moments
    private async Task startAndPayAsync()
    {
        await services.Host.InvokeMessageAndWaitAsync(new StartOrderFulfillment(FulfillmentId, Guid.NewGuid(), 100m));
        await services.Host.InvokeMessageAndWaitAsync(new PaymentReceived(FulfillmentId, 100m));
    }

    private static bool isPaid(SagaInstanceState state) => state.State.GetProperty(nameof(OrderFulfillment.IsPaid)).GetBoolean();

    [Fact]
    public async Task the_history_of_a_Guid_keyed_saga_is_read_by_its_identity_as_text()
    {
        await startAndPayAsync();

        var page = await history.ReadSagaHistoryAsync(OrderFulfillmentName, FulfillmentId.ToString(),
            new SagaHistoryPageRequest(), ct);

        page.Events.Select(x => x.DotNetTypeName)
            .ShouldBe([typeof(OrderFulfillmentStarted).FullName, typeof(PaymentConfirmed).FullName]);
        page.TotalCount.ShouldBe(2);
    }

    [Fact]
    public async Task a_Guid_keyed_saga_is_read_at_a_version_by_its_identity_as_text()
    {
        await startAndPayAsync();

        var started = await history.ReadSagaAtAsync(OrderFulfillmentName, FulfillmentId.ToString(), 1, ct);
        var paid = await history.ReadSagaAtAsync(OrderFulfillmentName, FulfillmentId.ToString(), 2, ct);

        started.ShouldNotBeNull();
        isPaid(started).ShouldBeFalse();
        started.Identity.ShouldBe(FulfillmentId);

        paid.ShouldNotBeNull();
        isPaid(paid).ShouldBeTrue();
    }

    [Fact]
    public async Task a_Guid_keyed_saga_is_read_at_a_timestamp_by_its_identity_as_text()
    {
        await startAndPayAsync();

        // The store's own timestamp, so the two clocks never have to agree. Not every store records time finely enough to
        // tell the two events apart, so this reads at the later one only
        var paidAt = (await history.ReadSagaHistoryAsync(OrderFulfillmentName, FulfillmentId,
            new SagaHistoryPageRequest(), ct)).Events.Last().Timestamp;

        var paid = await history.ReadSagaAtAsync(OrderFulfillmentName, FulfillmentId.ToString(), paidAt, ct);

        paid.ShouldNotBeNull();
        paid.Identity.ShouldBe(FulfillmentId);
        isPaid(paid).ShouldBeTrue();
    }

    [Fact]
    public async Task a_Guid_keyed_saga_is_read_by_its_identity_as_text()
    {
        await startAndPayAsync();

        var state = await ((ISagaStoreDiagnostics)history).ReadSagaAsync(OrderFulfillmentName, FulfillmentId.ToString(), ct);

        state.ShouldNotBeNull();
        isPaid(state).ShouldBeTrue();
    }

    [Fact]
    public async Task a_saga_keyed_by_a_strong_typed_id_is_read_by_its_identity_as_text()
    {
        await services.Host.InvokeMessageAndWaitAsync(new ShipParcel(ParcelId));
        var text = ParcelId.Value.ToString();

        var page = await history.ReadSagaHistoryAsync(ParcelName, text, new SagaHistoryPageRequest(), ct);
        page.Events.Single().DotNetTypeName.ShouldBe(typeof(ParcelShipped).FullName);

        var atVersion = await history.ReadSagaAtAsync(ParcelName, text, 1, ct);
        atVersion.ShouldNotBeNull();
        atVersion.Identity.ShouldBe(ParcelId);

        var atTimestamp = await history.ReadSagaAtAsync(ParcelName, text, page.Events.Single().Timestamp, ct);
        atTimestamp.ShouldNotBeNull();

        var current = await ((ISagaStoreDiagnostics)history).ReadSagaAsync(ParcelName, text, ct);
        current.ShouldNotBeNull();

        // And an operator completes it by the same text
        var completed = await ((ISagaStoreDiagnostics)history).CompleteSagaAsync(ParcelName, text, "shipped by hand", ct);
        completed.Outcome.ShouldBe(SagaTerminationOutcome.CompletionAppended);
    }

    // The value a strong-typed id wraps reads it too, as the Guid itself
    [Fact]
    public async Task a_saga_keyed_by_a_strong_typed_id_is_read_by_the_Guid_it_wraps()
    {
        await services.Host.InvokeMessageAndWaitAsync(new ShipParcel(ParcelId));

        var page = await history.ReadSagaHistoryAsync(ParcelName, ParcelId.Value, new SagaHistoryPageRequest(), ct);
        page.Events.Single().DotNetTypeName.ShouldBe(typeof(ParcelShipped).FullName);

        var current = await ((ISagaStoreDiagnostics)history).ReadSagaAsync(ParcelName, ParcelId.Value, ct);
        current.ShouldNotBeNull();
    }
}

[Collection(nameof(FulfillmentCollection))]
public class reading_an_event_sourced_sagas_history_by_its_identity_as_text_on_marten_6701(InlineFulfillmentServices services)
    : reading_an_event_sourced_sagas_history_by_its_identity_as_text_6701(services);

[Collection(nameof(LiveFulfillmentCollection))]
public class reading_a_live_event_sourced_sagas_history_by_its_identity_as_text_on_marten_6701(LiveFulfillmentServices services)
    : reading_an_event_sourced_sagas_history_by_its_identity_as_text_6701(services);

[Collection(nameof(PolecatFulfillmentCollection))]
public class reading_an_event_sourced_sagas_history_by_its_identity_as_text_on_polecat_6701(PolecatFulfillmentServices services)
    : reading_an_event_sourced_sagas_history_by_its_identity_as_text_6701(services);

[Collection(nameof(FisherFulfillmentCollection))]
public class reading_an_event_sourced_sagas_history_by_its_identity_as_text_on_fisher_6701(FisherFulfillmentServices services)
    : reading_an_event_sourced_sagas_history_by_its_identity_as_text_6701(services);
