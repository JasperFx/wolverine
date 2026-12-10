using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Mvc;
using Fisher;
using Wolverine.Fisher;

namespace FisherTests.Sample;

// GH-6360. The samples on the Fisher outbox page. outbox_samples_end_to_end runs every one of them

public record CreateOrder(string Description);

public record CreateOrderLonghand(string Description);

public record OrderCreated(Guid Id);

public class Order
{
    public Guid Id { get; set; }
    public string Description { get; set; } = null!;
}

public static class CreateOrderLonghandHandler
{
    #region sample_fisher_longhand_order_handler

    public static async Task Handle(
        CreateOrderLonghand command,
        IDocumentSession session,
        IFisherOutbox outbox,
        CancellationToken cancellation)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Description = command.Description
        };

        // Register the new document with Fisher
        session.Store(order);

        // Hold on though, this message isn't actually sent
        // until the Fisher session is committed
        await outbox.SendAsync(new OrderCreated(order.Id));

        // This commits the database transaction, *then* flushes the
        // previously registered messages to Wolverine's sending
        // agents
        await session.SaveChangesAsync(cancellation);
    }

    #endregion
}

#region sample_fisher_outbox_in_mvc_controller

public class CreateOrderController : ControllerBase
{
    [HttpPost("/orders/controller")]
    public async Task Create(
        [FromBody] CreateOrder command,
        [FromServices] IDocumentSession session,
        [FromServices] IFisherOutbox outbox)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Description = command.Description
        };

        // Register the new document with Fisher
        session.Store(order);

        // Don't worry, this message doesn't go out until
        // after the Fisher transaction succeeds
        await outbox.PublishAsync(new OrderCreated(order.Id));

        // Commit the Fisher transaction
        await session.SaveChangesAsync();
    }
}

#endregion

public static class OrderMinimalApi
{
    public static void MapOrderMinimalApi(this WebApplication app)
    {
        #region sample_fisher_outbox_in_minimal_api

        app.MapPost("/orders/minimal", async (CreateOrder command, IDocumentSession session, IFisherOutbox outbox) =>
        {
            var order = new Order
            {
                Id = Guid.CreateVersion7(),
                Description = command.Description
            };

            // Register the new document with Fisher
            session.Store(order);

            // Don't worry, this message doesn't go out until
            // after the Fisher transaction succeeds
            await outbox.PublishAsync(new OrderCreated(order.Id));

            // Commit the Fisher transaction
            await session.SaveChangesAsync();
        });

        #endregion
    }
}

public class OrderService
{
    private readonly IDocumentStore _store;
    private readonly IFisherOutbox _outbox;

    public OrderService(IDocumentStore store, IFisherOutbox outbox)
    {
        _store = store;
        _outbox = outbox;
    }

    #region sample_fisher_outbox_enroll

    public async Task CreateOrderAsync(string description, CancellationToken cancellation)
    {
        // A session your own code opens, rather than the one
        // Wolverine or the container hands you
        await using var session = _store.LightweightSession();

        // Enroll it in the outbox, so the messages published below
        // are persisted with this session's transaction and only
        // go out once it commits
        _outbox.Enroll(session);

        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Description = description
        };

        session.Store(order);

        await _outbox.PublishAsync(new OrderCreated(order.Id));

        await session.SaveChangesAsync(cancellation);
    }

    #endregion
}
