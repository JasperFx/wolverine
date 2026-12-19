namespace TutorialSamples.Modules.Orders
{
    #region sample_modules_place_order
    public record PlaceOrder(string OrderId);

    public record OrderPlaced(string OrderId);

    public static class PlaceOrderHandler
    {
        public static OrderPlaced Handle(PlaceOrder command)
        {
            // actually do stuff to place a new order...

            // Returning this from the method will "cascade" this
            // object as a message. Essentially just publishing
            // this as a message to any active subscribers in the
            // Wolverine system
            return new OrderPlaced(command.OrderId);
        }
    }
    #endregion
}

namespace TutorialSamples.Modules.Shipping
{
    using Microsoft.Extensions.Logging;
    using TutorialSamples.Modules.Orders;

    #region sample_modules_shipping_handler
    // In the Shipping module
    public static class OrderPlacedHandler
    {
        public static void Handle(OrderPlaced @event, ILogger logger)
            => logger.LogInformation("Shipping got a new order {OrderId}", @event.OrderId);
    }
    #endregion
}

namespace TutorialSamples.Modules.Billing
{
    using Microsoft.Extensions.Logging;
    using TutorialSamples.Modules.Orders;

    #region sample_modules_billing_handler
    // In the Billing module
    public static class OrderPlacedHandler
    {
        public static void Handle(OrderPlaced @event, ILogger logger)
            => logger.LogInformation("Billing got a new order {OrderId}", @event.OrderId);
    }
    #endregion
}
