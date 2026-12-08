namespace OrdersApi;

public enum OrderStatus
{
    Pending,
    Shipped,
    Cancelled
}

public class Order
{
    public Guid Id { get; set; }
    public string Customer { get; set; } = null!;
    public decimal Total { get; set; }
    public OrderStatus Status { get; set; }
    public string? Notes { get; set; }
    public DateOnly? DeliverBy { get; set; }

    // The ETag of the conditional requests on GET and PATCH
    public int Version { get; set; } = 1;
}

public record PlaceOrder(string Customer, decimal Total, string? Notes, DateOnly? DeliverBy);

public record ReceiptStored(Guid OrderId, int Length, string ContentType);
