using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine.Http;

namespace ItemService.Orders;

public record PlaceOrder(string OrderId, string CustomerId, decimal Amount);

public static class PlaceOrderEndpoint
{
    // Starts the Order saga. The saga itself is stored by EF Core in OrdersDbContext
    [WolverinePost("/orders"), EmptyResponse]
    public static OrderPlaced Post(PlaceOrder command)
        => new(command.OrderId, command.CustomerId, command.Amount);
}

// Stand-ins for the services the saga talks to. In a real system these would
// often live in other services, and nothing in the saga would change
public static class CreditHandler
{
    public const decimal CreditLimit = 1000m;

    public static object Handle(ReserveCredit command)
        => command.Amount <= CreditLimit
            ? new CreditReserved(command.OrderId, command.CustomerId)
            : new CreditLimitExceeded(command.OrderId, command.CustomerId);
}

public static class OrderDecisionHandler
{
    public static OrderApproved Handle(ApproveOrder command) => new(command.OrderId);

    public static OrderRejected Handle(RejectOrder command) => new(command.OrderId);
}
