namespace HybridHandlers;

#region sample_hybrid_order_types
public enum OrderStatus { Placed, Shipped, Cancelled }

public class Order
{
    public Guid Id { get; set; }
    public OrderStatus Status { get; set; }
    public string? CancelledBy { get; set; }
}

// The command, from a customer's browser or from the warehouse
public record CancelOrder(Guid OrderId, string Reason);

// Published when an order is cancelled
public record OrderCancelled(Guid OrderId, string Reason);
#endregion
