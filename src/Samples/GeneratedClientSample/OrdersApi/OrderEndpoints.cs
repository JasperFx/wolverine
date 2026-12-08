using System.Runtime.CompilerServices;
using Microsoft.AspNetCore.Mvc;
using Wolverine.Http;
using Wolverine.Persistence;

namespace OrdersApi;

public static class PlaceOrderEndpoint
{
    // A request without a customer is a 400 ProblemDetails before the endpoint runs
    public static ProblemDetails Validate(PlaceOrder command)
        => string.IsNullOrWhiteSpace(command.Customer)
            ? new ProblemDetails { Status = 400, Title = "Invalid order", Detail = "An order needs a customer" }
            : WolverineContinue.NoProblems;

    // 201 with a Location header and the new order
    /// <summary>Places a new order</summary>
    [WolverinePost("/orders")]
    public static (CreationResponse<Order>, IStorageAction<Order>) Post(PlaceOrder command)
    {
        var order = new Order
        {
            Id = Guid.NewGuid(),
            Customer = command.Customer,
            Total = command.Total,
            Notes = command.Notes,
            DeliverBy = command.DeliverBy
        };

        return (new CreationResponse<Order>($"/orders/{order.Id}", order), Storage.Insert(order));
    }
}

public static class GetOrderEndpoint
{
    // 404 when there is no such order, and 304 when If-None-Match matches its version
    /// <summary>Gets one order</summary>
    [ConditionalRequest]
    [WolverineGet("/orders/{id}")]
    public static Order Get([Entity] Order order) => order;
}

public static class SearchOrdersEndpoint
{
    // Query string parameters of several types
    /// <summary>Searches the orders</summary>
    [WolverineGet("/orders")]
    public static IReadOnlyList<Order> Search(
        [All] IReadOnlyList<Order> orders,
        OrderStatus? status,
        string? customer,
        DateOnly? deliverBefore,
        int? limit)
    {
        IEnumerable<Order> matching = orders.OrderBy(x => x.Customer);
        if (status.HasValue) matching = matching.Where(x => x.Status == status);
        if (customer != null) matching = matching.Where(x => x.Customer == customer);
        if (deliverBefore.HasValue) matching = matching.Where(x => x.DeliverBy < deliverBefore);
        if (limit.HasValue) matching = matching.Take(limit.Value);

        return matching.ToList();
    }
}

#region sample_generated_client_patch_endpoint
public static class PatchOrderEndpoint
{
    // A patch that cannot be applied is a 422 ProblemDetails
    public static ProblemDetails Validate(MergePatch<Order> patch, [Entity] Order order)
        => patch.ApplyToOrProblem(order);

    // If-Match is required (428 without it), and a stale one is a 412
    /// <summary>Changes an order with a JSON Merge Patch</summary>
    [ConditionalRequest(RequireIfMatch = true)]
    [WolverinePatch("/orders/{id}")]
    // Describes the 422 of ApplyToOrProblem(), so the generated client reads it as a ProblemDetails
    [ProducesResponseType<ProblemDetails>(422, "application/problem+json")]
    public static (Order, IStorageAction<Order>) Patch(MergePatch<Order> patch, [Entity] Order order)
    {
        order.Version++;
        return (order, Storage.Update(order));
    }
}
#endregion

public static class OrderReceiptEndpoint
{
    // The raw bytes of a PDF; any other content type is a 415
    /// <summary>Stores the PDF receipt of an order</summary>
    [WolverinePut("/orders/{id}/receipt"), AcceptsContentType("application/pdf")]
    public static ReceiptStored Put([RawBody] byte[] body, [Entity] Order order)
        => new(order.Id, body.Length, "application/pdf");
}

public static class OrderFeedEndpoint
{
    // Newline delimited JSON, one order per line
    /// <summary>Streams every order</summary>
    [StreamResponse]
    [WolverineGet("/orders/feed")]
    public static async IAsyncEnumerable<Order> Feed(
        [All] IReadOnlyList<Order> orders,
        [EnumeratorCancellation] CancellationToken cancellation = default)
    {
        foreach (var order in orders.OrderBy(x => x.Customer))
        {
            cancellation.ThrowIfCancellationRequested();
            await Task.Yield();
            yield return order;
        }
    }
}

public static class DeleteOrderEndpoint
{
    // 204 with no body
    /// <summary>Deletes an order</summary>
    [WolverineDelete("/orders/{id}")]
    public static IStorageAction<Order> Delete([Entity] Order order) => Storage.Delete(order);
}
