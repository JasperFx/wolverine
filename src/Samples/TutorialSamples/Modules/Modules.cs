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

namespace TutorialSamples.Modules.Orders
{
    using Marten;
    using Wolverine;

    // A Marten store of the Orders module's own
    public interface IOrdersStore : IDocumentStore;

    // Any type in the module will do to point at its assembly or namespace
    public class OrdersModule;

    public static class OrdersModuleStorage
    {
        public static void ByAssembly(WolverineOptions opts)
        {
            #region sample_modules_ancillary_storage_by_assembly
            // In the module's IWolverineExtension, or wherever you bootstrap it
            opts.Policies.UseAncillaryStorageFromAssemblyContaining<OrdersModule>(typeof(IOrdersStore));
            #endregion
        }

        public static void ByNamespace(WolverineOptions opts)
        {
            #region sample_modules_ancillary_storage_by_namespace
            opts.Policies.UseAncillaryStorageFromNamespaceContaining<OrdersModule>(typeof(IOrdersStore));
            #endregion
        }
    }
}
