using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace ActorTests.Specs;

// GH-6947. The actors the placement specifications are written about: an order, its lines and its shipments, whose
// ids start with the order's id, "order-123/line-4"

public record OpenPurchaseOrder([property: SagaIdentity] string OrderId);

public record AddOrderLine([property: SagaIdentity] string LineId);

public record PlanShipment([property: SagaIdentity] string ShipmentId);

[WolverineIgnore]
[Actor("purchase-order")]
public class PurchaseOrder : Actor
{
    public string Id { get; set; } = null!;

    public static PurchaseOrder Start(OpenPurchaseOrder command) => new() { Id = command.OrderId };
}

/// <summary>One line of an order: placed with its order, in the order's slot, by PlacementSpecHost</summary>
[WolverineIgnore]
[Actor("order-line")]
public class OrderLine : Actor
{
    public string Id { get; set; } = null!;

    public static OrderLine Start(AddOrderLine command) => new() { Id = command.LineId };
}

/// <summary>One shipment of an order: placed by the key "order", worked out from its id, by PlacementSpecHost</summary>
[WolverineIgnore]
[Actor("shipment")]
public class Shipment : Actor
{
    public string Id { get; set; } = null!;

    public static Shipment Start(PlanShipment command) => new() { Id = command.ShipmentId };
}
