namespace Wolverine.Bobcat.EventModel.Tests.Clinic;

// For PendingSpecRehearsalFixesTests (Wolverine 7.2 release rehearsal, F11 and F12)
public record ExternalStockReported(Guid StockedProductId, int Quantity);
public record ExternalPriceReported(Guid StockedProductId, decimal Price);
public record OpenStockedProduct(Guid StockedProductId);
public record PublishStockedProduct(Guid StockedProductId);
public record StockCounted(Guid StockedProductId, int Quantity);
public record PriceSet(Guid StockedProductId, decimal Price);
public record StockedProductOpened(Guid StockedProductId);
public record StockedProductPublished(Guid StockedProductId);

public class StockedProduct
{
    public Guid Id { get; set; }
}

// For PendingSpecStartsOrAppendsTests (Wolverine 7.2 release rehearsal, F5)
public record AddToCart(Guid ShoppingCartId, Guid StockedProductId);
public record ShoppingCartCreated(Guid ShoppingCartId);
public record AddedToCart(Guid ShoppingCartId, Guid StockedProductId);

public class ShoppingCart
{
    public Guid Id { get; set; }
}
