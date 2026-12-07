using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Marten;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Marten;

namespace WebApiWithMarten;

// An MVC controller using Wolverine's outbox by hand. Wolverine.Http (OrderEndpoints.cs)
// is less code, but the outbox works from any ASP.NET Core code
#region sample_createordercontroller
public class CreateOrderController : ControllerBase
{
    [HttpPost("/orders/controller")]
    public async Task Create(
        [FromBody] CreateOrder command,
        [FromServices] IDocumentSession session,
        [FromServices] IMartenOutbox outbox)
    {
        var order = new Order
        {
            Id = Guid.CreateVersion7(),
            Description = command.Description
        };

        // Register the new document with Marten
        session.Store(order);

        // Don't worry, this message doesn't go out until
        // after the Marten transaction succeeds
        await outbox.PublishAsync(new OrderCreated(order.Id));

        // Commit the Marten transaction
        await session.SaveChangesAsync();
    }
}

#endregion
