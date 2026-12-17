using Wolverine;
using Wolverine.Attributes;

namespace MartenTests.Saga.ChildSagaSample;

// GH-6731: the docs sample of event-sourced parent and child sagas, adapted from the order and shipment workflows of
// Temporal's Order Management System reference application (https://github.com/temporalio/reference-app-orders-go)

#region sample_event_sourced_parent_saga_order
public record PlaceOrder(Guid OrderId, string CustomerId, Fulfillment[] Fulfillments);

// One part of an order that ships on its own, from one warehouse
public record Fulfillment(Guid ShipmentId, string Warehouse, string[] Items);

public record CancelOrder(Guid OrderId, string Reason);

// The order's own events
public record OrderPlaced(string CustomerId, int Fulfillments);
public record FulfillmentDelivered(Guid ShipmentId, string Courier);
public record FulfillmentFailed(Guid ShipmentId, string Reason);

// The order is the parent: one Shipment child saga per fulfillment
[WolverineIgnore] // Kept out of the other tests' handler discovery
public class Order : EventSourcedSaga
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = "";
    public List<Guid> Delivered { get; set; } = [];
    public List<Guid> Failed { get; set; } = [];

    // Start is static and returns events: the order's state comes only from its stream. StartChild() still needs an
    // order with its id to start the shipments from
    public static (OrderPlaced, OutgoingMessages) Start(PlaceOrder command)
    {
        var order = new Order { Id = command.OrderId };

        var shipments = new OutgoingMessages();
        shipments.AddRange(command.Fulfillments.Select(f =>
            order.StartChild<Shipment>(new RequestShipment(f.ShipmentId, f.Warehouse, f.Items))));

        // Wolverine appends a wolverine_saga_child_started event per shipment after this one
        return (new OrderPlaced(command.CustomerId, command.Fulfillments.Length), shipments);
    }

    public void Apply(OrderPlaced e) => CustomerId = e.CustomerId;
    public void Apply(FulfillmentDelivered e) => Delivered.Add(e.ShipmentId);
    public void Apply(FulfillmentFailed e) => Failed.Add(e.ShipmentId);

    // child.Child is the shipment's final state, with the events of its last message applied
    public FulfillmentDelivered Handle(ChildSagaCompleted<Shipment> child)
    {
        completeWhenEveryShipmentIsBack();
        return new FulfillmentDelivered(child.Child.Id, child.Child.Courier!);
    }

    // A lost shipment fails its fulfillment, not the whole order
    public FulfillmentFailed Handle(ChildSagaFailed<Shipment> child)
    {
        completeWhenEveryShipmentIsBack();
        return new FulfillmentFailed(child.Child.Id, child.Reason ?? "unknown");
    }

    // Every shipment still on its way is cancelled
    public OutgoingMessages Handle(CancelOrder command)
    {
        MarkCompleted();
        return CancelChildren(command.Reason);
    }

    private void completeWhenEveryShipmentIsBack()
    {
        // Wolverine removed the reporting shipment from the running children before this handler
        if (!HasRunningChildren()) MarkCompleted();
    }
}
#endregion

#region sample_event_sourced_child_saga_shipment
public record RequestShipment(Guid ShipmentId, string Warehouse, string[] Items);

// What the courier tells us, and what we ask of it
public record BookCourier(Guid ShipmentId, string Warehouse);
public record CourierBooked(Guid ShipmentId, string Courier);
public record CourierDispatched(Guid ShipmentId);
public record CourierDelivered(Guid ShipmentId);
public record CourierLostPackage(Guid ShipmentId, string Reason);

// The shipment's own events
public record ShipmentRequested(string Warehouse, string[] Items);
public record ShipmentBooked(string Courier);
public record ShipmentDispatched;
public record ShipmentDelivered;
public record ShipmentLost(string Reason);

public enum ShipmentStage
{
    Requested,
    Booked,
    Dispatched,
    Delivered,
    Lost
}

// The shipment is the child. It doesn't know about the order: completing is its result
[WolverineIgnore]
public class Shipment : EventSourcedSaga
{
    public Guid Id { get; set; }
    public string Warehouse { get; set; } = "";
    public string? Courier { get; set; }
    public ShipmentStage Stage { get; set; }

    // Wolverine appends a wolverine_saga_parent_linked event after this one, naming the order. Anything an event-sourced
    // saga returns is an event unless it's in an OutgoingMessages, so the message to the courier goes in one
    public static (ShipmentRequested, OutgoingMessages) Start(RequestShipment command)
        => (new ShipmentRequested(command.Warehouse, command.Items), [new BookCourier(command.ShipmentId, command.Warehouse)]);

    public void Apply(ShipmentRequested e) => Warehouse = e.Warehouse;

    public void Apply(ShipmentBooked e)
    {
        Courier = e.Courier;
        Stage = ShipmentStage.Booked;
    }

    public void Apply(ShipmentDispatched _) => Stage = ShipmentStage.Dispatched;
    public void Apply(ShipmentDelivered _) => Stage = ShipmentStage.Delivered;
    public void Apply(ShipmentLost _) => Stage = ShipmentStage.Lost;

    public ShipmentBooked Handle(CourierBooked message) => new(message.Courier);

    public ShipmentDispatched Handle(CourierDispatched _) => new();

    // The order hears ChildSagaCompleted<Shipment>
    public ShipmentDelivered Handle(CourierDelivered _)
    {
        MarkCompleted();
        return new ShipmentDelivered();
    }

    // The order hears ChildSagaFailed<Shipment>, with this reason
    public ShipmentLost Handle(CourierLostPackage message)
    {
        MarkFailed(message.Reason);
        return new ShipmentLost(message.Reason);
    }
}
#endregion

// The courier integration, which the sample doesn't need
[WolverineIgnore]
public static class BookCourierHandler
{
    public static void Handle(BookCourier _)
    {
    }
}
