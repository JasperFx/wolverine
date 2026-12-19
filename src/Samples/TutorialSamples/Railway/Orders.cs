using Marten;
using Microsoft.AspNetCore.Http;
using Wolverine;
using Wolverine.Http;
using Wolverine.Persistence;

namespace TutorialSamples.Railway;

public class Order
{
    public Guid Id { get; set; }
    public bool HasShipped { get; set; }
}

public class Customer
{
    public Guid Id { get; set; }
    public bool IsOnHold { get; set; }
}

public record MailOvernight(Guid OrderId);

public static class MailOvernightHandler
{
    public static void Handle(MailOvernight message) { }
}

#region sample_railway_ship_order
public record ShipOrder(Guid OrderId, Guid CustomerId);

public static class ShipOrderHandler
{
    // This would be called first
    public static async Task<(HandlerContinuation, Order?, Customer?)> LoadAsync(
        ShipOrder command, IDocumentSession session, CancellationToken token)
    {
        var order = await session.LoadAsync<Order>(command.OrderId, token);
        var customer = await session.LoadAsync<Customer>(command.CustomerId, token);

        return order == null || customer == null
            ? (HandlerContinuation.Stop, order, customer)
            : (HandlerContinuation.Continue, order, customer);
    }

    // The main method becomes the "happy path", which also helps simplify it
    public static IEnumerable<object> Handle(ShipOrder command, Order order, Customer customer)
    {
        // use the command data, plus the related Order & Customer data to
        // "decide" what action to take next

        yield return new MailOvernight(order.Id);
    }
}
#endregion

#region sample_railway_expedite_order
public record ExpediteOrder(Guid OrderId, Guid CustomerId);

public static class ExpediteOrderHandler
{
    // Any message at all stops the processing, and Wolverine logs it
    public static IEnumerable<string> Validate(Order order, Customer customer)
    {
        if (order.HasShipped) yield return "The order has already shipped";
        if (customer.IsOnHold) yield return "The customer's account is on hold";
    }

    // [Entity] loads by OrderId and CustomerId, and stops if either one is missing
    public static MailOvernight Handle(ExpediteOrder command, [Entity] Order order, [Entity] Customer customer)
        => new(order.Id);
}
#endregion

#region sample_railway_iresult
public static class ReturnOrderEndpoint
{
    public static IResult Before([Entity] Order order)
    {
        return order.HasShipped
            ? WolverineContinue.Result()
            : Results.Conflict("This order hasn't shipped yet");
    }

    [WolverinePost("/orders/{id}/return")]
    public static MailReturnLabel Post(Guid id) => new(id);
}

public record MailReturnLabel(Guid OrderId);
#endregion
