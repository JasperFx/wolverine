using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
namespace WebApiWithMarten;

public class Order
{
    public Guid Id { get; set; }
    public string Description { get; set; } = null!;
}

// The same command, handled three different ways in OrderHandlers.cs
public record CreateOrder(string Description);

public record CreateUrgentOrder(string Description);

public record CreateOrderLonghand(string Description);

// Published through the outbox whichever way the order was created. Program.cs
// routes it to the "important" local queue, which has a durable inbox
public record OrderCreated(Guid Id);

public static class OrderCreatedHandler
{
    public static void Handle(OrderCreated created, ILogger logger)
    {
        logger.LogInformation("I got an OrderCreated {Id}", created.Id);
    }
}
