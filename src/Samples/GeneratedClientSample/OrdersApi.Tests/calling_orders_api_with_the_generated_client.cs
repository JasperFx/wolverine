using System.Text;
using System.Text.Json;
using Microsoft.Kiota.Abstractions;
using OrdersApi.Client;
using OrdersApi.Client.Models;

namespace GeneratedClientTests;

/// <summary>GH-6282: the Kiota client generated from OrdersApi's OpenAPI document, calling every kind of endpoint</summary>
public class calling_orders_api_with_the_generated_client : IClassFixture<OrdersApiFixture>
{
    private readonly OrdersClient _client;

    public calling_orders_api_with_the_generated_client(OrdersApiFixture fixture)
    {
        _client = fixture.Client;
    }

    private static CancellationToken cancellation => TestContext.Current.CancellationToken;

    private async Task<Order> placeOrderAsync(string customer, double total = 100)
    {
        var created = await _client.Orders.PostAsync(new PlaceOrder { Customer = customer, Total = total },
            cancellationToken: cancellation);
        return created!.Value!;
    }

    [Fact]
    public async Task place_an_order_and_read_it_back()
    {
        #region sample_generated_client_post_and_get
        // POST /orders answers 201 with the new order in a CreationResponse
        var created = await _client.Orders.PostAsync(new PlaceOrder
        {
            Customer = "Han",
            Total = 125.50,
            DeliverBy = new Date(2027, 1, 15)
        }, cancellationToken: cancellation);

        created!.Url.ShouldBe($"/orders/{created.Value!.Id}");

        // GET /orders/{id}: the route parameter is an indexer on the request builder
        var order = await _client.Orders[created.Value.Id!.Value].GetAsync(cancellationToken: cancellation);

        order!.Customer.ShouldBe("Han");
        order.Status.ShouldBe(OrderStatus.Pending);
        order.DeliverBy.ShouldBe(new Date(2027, 1, 15));
        #endregion
    }

    [Fact]
    public async Task a_refused_request_is_a_problem_details_exception()
    {
        #region sample_generated_client_problem_details
        // The 400 ProblemDetails response is in the OpenAPI document, so the client throws it as a typed exception
        var problem = await Should.ThrowAsync<ProblemDetails>(() =>
            _client.Orders.PostAsync(new PlaceOrder { Customer = "", Total = 10 }, cancellationToken: cancellation));

        problem.ResponseStatusCode.ShouldBe(400);
        problem.Status.ShouldBe(400);
        problem.Detail.ShouldBe("An order needs a customer");
        #endregion
    }

    [Fact]
    public async Task a_missing_order_is_an_api_exception()
    {
        #region sample_generated_client_missing_entity
        // An empty 404 has no body to read, so it is Kiota's ApiException with the status code
        var missing = await Should.ThrowAsync<ApiException>(() =>
            _client.Orders[Guid.NewGuid()].GetAsync(cancellationToken: cancellation));

        missing.ResponseStatusCode.ShouldBe(404);
        #endregion
    }

    [Fact]
    public async Task search_with_query_string_parameters()
    {
        var customer = "Lando " + Guid.NewGuid();
        await placeOrderAsync(customer);
        await placeOrderAsync(customer);
        await placeOrderAsync("Chewie " + Guid.NewGuid());

        #region sample_generated_client_query_parameters
        // The query string parameters are typed members of the request configuration
        var orders = await _client.Orders.GetAsync(x =>
        {
            x.QueryParameters.Customer = customer;
            x.QueryParameters.Status = OrderStatus.Pending;
            x.QueryParameters.Limit = 10;
        }, cancellation);
        #endregion

        orders!.Count.ShouldBe(2);
        orders.ShouldAllBe(x => x.Customer == customer);
    }

    [Fact]
    public async Task a_matching_if_none_match_is_not_modified()
    {
        var order = await placeOrderAsync("Leia");

        #region sample_generated_client_if_none_match
        // [ConditionalRequest] on the GET endpoint: a matching If-None-Match is a 304 with no body, which the
        // client returns as null. Header parameters are set on the request configuration
        var unchanged = await _client.Orders[order.Id!.Value].GetAsync(x =>
        {
            x.Headers.Add("If-None-Match", $"\"{order.Version}\"");
        }, cancellation);

        unchanged.ShouldBeNull();
        #endregion
    }

    [Fact]
    public async Task patch_with_if_match()
    {
        var order = await placeOrderAsync("Luke");
        var item = _client.Orders[order.Id!.Value];

        #region sample_generated_client_patch
        // The merge patch body is described as an Order, and the client sends only the members that are set
        var patch = new Order { Notes = "Leave it with the droids" };

        // RequireIfMatch = true: no If-Match is a 428 ProblemDetails
        var required = await Should.ThrowAsync<ProblemDetails>(() =>
            item.PatchAsync(patch, cancellationToken: cancellation));
        required.ResponseStatusCode.ShouldBe(428);

        // A stale version is a 412 ProblemDetails
        var stale = await Should.ThrowAsync<ProblemDetails>(() =>
            item.PatchAsync(patch, x => x.Headers.Add("If-Match", "\"99\""), cancellation));
        stale.ResponseStatusCode.ShouldBe(412);

        // The current version lets the patch through
        var patched = await item.PatchAsync(patch, x => x.Headers.Add("If-Match", $"\"{order.Version}\""),
            cancellation);

        patched!.Notes.ShouldBe("Leave it with the droids");
        patched.Customer.ShouldBe("Luke");
        patched.Version.ShouldBe(order.Version + 1);
        #endregion
    }

    [Fact]
    public async Task a_patch_that_cannot_be_applied_is_a_problem_details_exception()
    {
        var order = await placeOrderAsync("Jyn");

        // An unknown member makes ApplyToOrProblem() answer 422
        var patch = new Order { AdditionalData = { ["nickname"] = "Stardust" } };

        var problem = await Should.ThrowAsync<ProblemDetails>(() => _client.Orders[order.Id!.Value]
            .PatchAsync(patch, x => x.Headers.Add("If-Match", $"\"{order.Version}\""), cancellation));

        problem.ResponseStatusCode.ShouldBe(422);
    }

    [Fact]
    public async Task upload_a_raw_body()
    {
        var order = await placeOrderAsync("Wedge");

        #region sample_generated_client_raw_body
        // A [RawBody] byte[] endpoint taking application/pdf is a Stream parameter in the client
        using var pdf = new MemoryStream(Encoding.ASCII.GetBytes("%PDF-1.7 a receipt"));
        var stored = await _client.Orders[order.Id!.Value].Receipt.PutAsync(pdf, cancellationToken: cancellation);

        stored!.Length.ShouldBe(18);
        stored.ContentType.ShouldBe("application/pdf");
        #endregion
    }

    [Fact]
    public async Task read_a_streamed_response()
    {
        var customer = "Biggs " + Guid.NewGuid();
        await placeOrderAsync(customer);

        #region sample_generated_client_streamed_response
        // A [StreamResponse] endpoint writes newline delimited JSON, which the client hands back as a Stream
        await using var stream = await _client.Orders.Feed.GetAsync(cancellationToken: cancellation);
        using var reader = new StreamReader(stream!);

        var customers = new List<string>();
        while (await reader.ReadLineAsync(cancellation) is { } line)
        {
            if (line.Length == 0) continue;
            using var json = JsonDocument.Parse(line);
            customers.Add(json.RootElement.GetProperty("customer").GetString()!);
        }
        #endregion

        customers.ShouldContain(customer);
    }

    [Fact]
    public async Task delete_an_order()
    {
        var order = await placeOrderAsync("Porkins");

        await _client.Orders[order.Id!.Value].DeleteAsync(cancellationToken: cancellation);

        var missing = await Should.ThrowAsync<ApiException>(() =>
            _client.Orders[order.Id!.Value].GetAsync(cancellationToken: cancellation));
        missing.ResponseStatusCode.ShouldBe(404);
    }
}
