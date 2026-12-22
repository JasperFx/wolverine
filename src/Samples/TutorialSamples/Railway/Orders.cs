using System.ComponentModel.DataAnnotations;
using Marten;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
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

#region sample_railway_cancel_order
public record CancelOrder(Guid OrderId);

public static class CancelOrderEndpoint
{
    // Called first. The Order it returns is passed to the methods below
    public static Task<Order?> LoadAsync(CancelOrder command, IDocumentSession session, CancellationToken token)
        => session.LoadAsync<Order>(command.OrderId, token);

    // Called second. Any message from here is a 400
    public static IEnumerable<string> Validate(Order order)
    {
        if (order.HasShipped) yield return "The order has already shipped";
    }

    // The happy path. [Required] makes a missing Order a 404,
    // before Validate() is ever called
    [WolverinePost("/orders/cancel")]
    public static OrderCancelled Post(CancelOrder command, [Required] Order order) => new(order.Id);
}

public record OrderCancelled(Guid OrderId);
#endregion

// The rest back up claims in the tutorial that have no sample of their own

public record HoldOrder(Guid OrderId);

// ProblemDetails from a message handler's Validate method
public static class HoldOrderHandler
{
    public static ProblemDetails Validate([Entity] Order order)
        => order.HasShipped
            ? new ProblemDetails { Detail = "The order has already shipped", Status = 400 }
            : WolverineContinue.NoProblems;

    public static OrderHeld Handle(HoldOrder command) => new(command.OrderId);
}

public record OrderHeld(Guid OrderId);

public static class OrderHeldHandler
{
    public static void Handle(OrderHeld message) { }
}

// ProblemDetails as one item of a tuple, and a ProblemDetails with no Status
public record RefundOrder(Guid OrderId);

public static class RefundOrderEndpoint
{
    public static async Task<(ProblemDetails, Order?)> LoadAsync(RefundOrder command, IDocumentSession session)
    {
        var order = await session.LoadAsync<Order>(command.OrderId);
        if (order == null) return (new ProblemDetails { Detail = "No such order", Status = 404 }, null);

        return order.HasShipped
            ? (WolverineContinue.NoProblems, order)
            : (new ProblemDetails { Detail = "This order hasn't shipped yet" }, order);
    }

    [WolverinePost("/orders/refund")]
    public static string Post(RefundOrder command, Order order) => $"Refunded {order.Id}";
}
