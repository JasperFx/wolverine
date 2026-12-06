using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using JasperFx.Core;
using Marten;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Persistence;

namespace WebApiWithMarten;

public static class OrderHandler
{
    #region sample_shorthand_order_handler
    // Note that we're able to avoid doing any kind of asynchronous
    // code in this handler
    [Transactional]
    public static (OrderCreated, IStorageAction<Order>) Handle(CreateOrder command)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Description = command.Description
        };

        return (
            // Utilizing Wolverine's "cascading messages" functionality
            // to have this message sent through Wolverine
            new OrderCreated(order.Id),

            // Register the new document with Marten
            Storage.Insert(order));
    }

    #endregion
}

public static class UrgentOrderHandler
{
    #region sample_shorthand_order_handler_alternative
    [Transactional]
    public static (DeliveryMessage<OrderCreated>, IStorageAction<Order>) Handle(CreateUrgentOrder command)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Description = command.Description
        };

        return (
            // Still a cascading message, but with some control over how
            // it's sent: this one is discarded if it isn't delivered
            // within 5 minutes
            new OrderCreated(order.Id)
                .WithDeliveryOptions(new DeliveryOptions { DeliverWithin = 5.Minutes() }),

            // Register the new document with Marten
            Storage.Insert(order));
    }

    #endregion
}

public static class LonghandOrderHandler
{
    #region sample_longhand_order_handler
    public static async Task Handle(
        CreateOrderLonghand command,
        IDocumentSession session,
        IMartenOutbox outbox,
        CancellationToken cancellation)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Description = command.Description
        };

        // Register the new document with Marten
        session.Store(order);

        // Hold on though, this message isn't actually sent
        // until the Marten session is committed
        await outbox.SendAsync(new OrderCreated(order.Id));

        // This makes the database commits, *then* flushed the
        // previously registered messages to Wolverine's sending
        // agents
        await session.SaveChangesAsync(cancellation);
    }

    #endregion
}
