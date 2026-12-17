using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;

namespace MartenTests.Saga.ChildSagaSample;

// GH-6731: the event-sourced parent and child saga sample from the docs, on Marten
public class order_shipments_sample_6731 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<Order>()
                    .IncludeType<Shipment>()
                    .IncludeType(typeof(BookCourierHandler));
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "order_shipments";
                    m.AutoCreateSchemaObjects = AutoCreate.All;
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine();
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<ITrackedSession> invokeAsync(object message)
        => _host.TrackActivity().Timeout(30.Seconds()).InvokeMessageAndWaitAsync(message);

    private async Task<string[]> streamOfAsync<TSaga>(Guid id) where TSaga : Wolverine.Saga
    {
        var history = (ISagaHistoryDiagnostics)_host.GetRuntime().SagaStorage;
        var page = await history.ReadSagaHistoryAsync(typeof(TSaga).FullName!, id, new SagaHistoryPageRequest(),
            TestContext.Current.CancellationToken);
        return page.Events.Select(x => x.EventTypeName).ToArray();
    }

    [Fact]
    public async Task an_order_hears_back_from_each_shipment()
    {
        var orderId = Guid.NewGuid();
        var delivered = Guid.NewGuid();
        var lost = Guid.NewGuid();

        await invokeAsync(new PlaceOrder(orderId, "customer-1", [
            new Fulfillment(delivered, "east", ["socks"]),
            new Fulfillment(lost, "west", ["boots"])
        ]));

        await invokeAsync(new CourierBooked(delivered, "Speedy"));
        await invokeAsync(new CourierDispatched(delivered));

        var session = await invokeAsync(new CourierDelivered(delivered));
        var report = session.Executed.SingleMessage<ChildSagaCompleted<Shipment>>();
        report.Child.Stage.ShouldBe(ShipmentStage.Delivered);
        report.Child.Courier.ShouldBe("Speedy");

        session = await invokeAsync(new CourierLostPackage(lost, "Fell off the truck"));
        session.Executed.SingleMessage<ChildSagaFailed<Shipment>>().Reason.ShouldBe("Fell off the truck");

        #region sample_event_sourced_child_saga_streams
        (await streamOfAsync<Order>(orderId)).ShouldBe([
            "order_placed",
            "wolverine_saga_child_started",  // the delivered shipment
            "wolverine_saga_child_started",  // the lost shipment
            "wolverine_saga_child_finished", // the delivered shipment reported back...
            "fulfillment_delivered",         // ...and the order's own event about it
            "wolverine_saga_child_finished", // the lost shipment reported its failure
            "fulfillment_failed",
            "wolverine_saga_completed"       // no shipment left running
        ]);

        (await streamOfAsync<Shipment>(delivered)).ShouldBe([
            "shipment_requested",
            "wolverine_saga_parent_linked",  // the order that started it
            "shipment_booked",
            "shipment_dispatched",
            "shipment_delivered",
            "wolverine_saga_completed"       // reported to the order in the same unit of work
        ]);
        #endregion
    }

    [Fact]
    public async Task cancelling_an_order_cancels_the_shipments_on_their_way()
    {
        var orderId = Guid.NewGuid();
        var shipmentId = Guid.NewGuid();

        await invokeAsync(new PlaceOrder(orderId, "customer-2", [new Fulfillment(shipmentId, "east", ["hat"])]));

        var session = await invokeAsync(new CancelOrder(orderId, "Customer changed their mind"));
        session.Executed.SingleMessage<CancelChildSaga<Shipment>>().Reason.ShouldBe("Customer changed their mind");

        (await streamOfAsync<Order>(orderId)).ShouldBe([
            "order_placed",
            "wolverine_saga_child_started",
            "wolverine_saga_child_finished", // cancelled
            "wolverine_saga_completed"
        ]);

        (await streamOfAsync<Shipment>(shipmentId)).Last().ShouldBe("wolverine_saga_completed");
    }
}
