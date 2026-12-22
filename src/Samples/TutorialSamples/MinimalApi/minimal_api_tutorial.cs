using System.Net.Http.Headers;
using Alba;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Http;
using Wolverine.Tracking;

namespace TutorialSamples.MinimalApi;

public class minimal_api_tutorial : IAsyncLifetime
{
    private IAlbaHost _host = null!;
    private IAlbaHost _firstVersion = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await start("TutorialSamples.MinimalApi", "TutorialSamples.MinimalApi.Shipping");
        _firstVersion = await start("TutorialSamples.MinimalApi.FirstVersion");
    }

    private static Task<IAlbaHost> start(params string[] namespaces) => TutorialHost.StartWithMartenAsync("tutorial_minimal", namespaces,
        builder =>
        {
            builder.Services.AddScoped<IOrderRepository, OrderRepository>();
            builder.Services.AddAuthentication("none").AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, NobodyHandler>("none", null);
            builder.Services.AddAuthorization(x => x.AddPolicy("AdminPolicy", p => p.RequireRole("Admin")));
        },
        http: opts =>
        {
            Configuration.PolicyForNamespace(opts);
            Configuration.RoutePrefixForNamespace(opts);
        },
        routes: app =>
        {
            app.UseAuthentication();
            app.UseAuthorization();
            if (namespaces.Length > 1)
            {
                Configuration.MapToHandlers(app);

                // A Minimal API route beside the Wolverine endpoints
                app.MapGet("/legacy/ping", () => "pong");
            }
        });

    public async ValueTask DisposeAsync()
    {
        await _host.DisposeAsync();
        await _firstVersion.DisposeAsync();
    }

    private async Task<Order> storeOrder()
    {
        var order = new Order { Id = Guid.CreateVersion7(), ProductName = "Shoes" };
        await _host.StoreAsync(order);
        return order;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task get_an_order(bool first)
    {
        var host = first ? _firstVersion : _host;
        var order = await storeOrder();

        (await host.GetAsJson<Order>($"/api/orders/{order.Id}"))!.ProductName.ShouldBe("Shoes");
        await host.Scenario(x =>
        {
            x.Get.Url($"/api/orders/{Guid.NewGuid()}");
            x.StatusCodeShouldBe(404);
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task create_an_order(bool first)
    {
        var host = first ? _firstVersion : _host;
        var (tracked, result) = await track(host, x =>
        {
            x.Post.Json(new CreateOrder("Hat")).ToUrl("/api/orders");
            x.StatusCodeShouldBe(201);
        });

        var id = (await result.ReadAsJsonAsync<CreationResponse<Guid>>())!.Value;
        result.Context.Response.Headers.Location.ToString().ShouldBe($"/api/orders/{id}");
        (await host.LoadAsync<Order>(id))!.ProductName.ShouldBe("Hat");

        if (!first) tracked.Executed.SingleMessage<OrderCreated>().OrderId.ShouldBe(id);
    }

    [Fact]
    public async Task several_messages()
    {
        var (tracked, _) = await track(_host, x =>
        {
            x.Post.Json(new CreateOrder("Hat", "jane@example.com")).ToUrl("/api/orders/rush");
            x.StatusCodeShouldBe(201);
        });

        tracked.Executed.SingleMessage<OrderCreated>();
        tracked.Executed.SingleMessage<NotifyWarehouse>();
        tracked.Executed.SingleMessage<SendConfirmationEmail>().Address.ShouldBe("jane@example.com");
    }

    [Fact]
    public async Task query_string_binding()
    {
        await storeOrder();
        (await _host.GetAsJson<Order[]>("/api/orders?page=1&pageSize=5"))!.Length.ShouldBe(1);
        (await _host.GetAsJson<Order[]>("/api/orders/search?page=2&pageSize=5"))!.ShouldBeEmpty();
        (await _host.GetAsJson<Order[]>("/api/orders/search"))!.Length.ShouldBe(1);
    }

    [Fact]
    public async Task as_parameters()
    {
        await storeOrder();
        (await _host.GetAsJson<Order[]>("/api/orders/paged?page=1&pageSize=5"))!.Length.ShouldBe(1);
        (await _host.GetAsJson<Order[]>("/api/orders/paged?page=2&pageSize=5"))!.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_query_string_value_that_cannot_be_parsed_is_a_400()
    {
        await _host.Scenario(x => { x.Get.Url("/api/orders?page=abc&pageSize=5"); x.StatusCodeShouldBe(400); });
    }

    [Fact]
    public async Task accept_response()
    {
        var id = Guid.NewGuid();
        await _host.Scenario(x =>
        {
            x.Post.Url($"/api/orders/{id}/ship");
            x.StatusCodeShouldBe(202);
            x.Header("Location").SingleValueShouldEqual($"/api/orders/{id}/shipment");
        });
    }

    [Fact]
    public async Task validate_returning_messages()
    {
        var result = await _host.Scenario(x =>
        {
            x.Post.Json(new CancelOrder(Guid.NewGuid(), "")).ToUrl("/api/orders/cancel");
            x.StatusCodeShouldBe(400);
        });
        (await result.ReadAsTextAsync()).ShouldContain("A reason is required");

        await _host.Scenario(x =>
        {
            x.Post.Json(new CancelOrder(Guid.NewGuid(), "Changed my mind")).ToUrl("/api/orders/cancel");
            x.ContentShouldBe("cancelled");
        });
    }

    [Fact]
    public async Task route_prefixes()
    {
        (await _host.GetAsJson<string[]>("/api/carriers"))!.ShouldBe(["UPS", "FedEx"]);
        await _host.Scenario(x => { x.Get.Url("/api/carriers/UPS"); x.ContentShouldBe("UPS"); });
        (await _host.GetAsJson<string[]>("/api/shipping/shipments"))!.ShouldBe(["One", "Two"]);
    }

    [Fact]
    public async Task minimal_api_routes_beside_wolverine_endpoints()
    {
        await _host.Scenario(x => { x.Get.Url("/legacy/ping"); x.ContentShouldBe("pong"); });
        await _host.Scenario(x => { x.Get.Url("/api/public/health"); x.ContentShouldBe("ok"); });
    }

    [Fact]
    public async Task upload_a_file()
    {
        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("notes"), "description");
        var file = new ByteArrayContent("hello"u8.ToArray());
        file.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
        form.Add(file, "file", "notes.txt");

        var response = await _host.Server.CreateClient().PostAsync("/api/upload", form, TestContext.Current.CancellationToken);
        var body = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        ((int)response.StatusCode).ShouldBe(200, body);
        body.ShouldContain("notes.txt");
    }

    [Fact]
    public async Task authorization()
    {
        await _host.Scenario(x =>
        {
            x.Get.Url("/api/admin/users");
            x.StatusCodeShouldBe(401);
        });

        await _host.Scenario(x => x.Get.Url("/api/public/health"));
    }

    [Fact]
    public async Task validation_and_middleware_by_namespace()
    {
        await _host.Scenario(x =>
        {
            x.Post.Json(new PlaceOrder("")).ToUrl("/api/orders/place");
            x.StatusCodeShouldBe(400);
        });

        await _host.Scenario(x =>
        {
            x.Post.Json(new PlaceOrder("Hat")).ToUrl("/api/orders/place");
            x.Header("X-Logged").SingleValueShouldEqual("true");
        });
    }

    [Fact]
    public async Task mapped_straight_to_handlers()
    {
        await _host.Scenario(x => x.Post.Json(new CreateOrder("Hat")).ToUrl("/orders"));

        var result = await _host.Scenario(x => x.Post.Json(new CreateOrder("Hat")).ToUrl("/orders/confirmed"));
        (await result.ReadAsJsonAsync<OrderConfirmation>())!.ProductName.ShouldBe("Hat");

        var order = await storeOrder();
        await _host.Scenario(x => x.Put.Json(new UpdateOrder(order.Id, "Boots")).ToUrl("/orders"));
        (await _host.LoadAsync<Order>(order.Id))!.ProductName.ShouldBe("Boots");

        await _host.Scenario(x => x.Delete.Json(new DeleteOrder(order.Id)).ToUrl("/orders"));
        (await _host.LoadAsync<Order>(order.Id)).ShouldBeNull();
    }

    [Fact]
    public void openapi_metadata()
    {
        var endpoint = _host.Services.GetServices<EndpointDataSource>().SelectMany(x => x.Endpoints)
            .OfType<RouteEndpoint>().Single(x => x.RoutePattern.RawText == "/api/orders/{id}/details");

        endpoint.Metadata.OfType<ITagsMetadata>().Single().Tags.ShouldBe(["Orders"]);
        endpoint.Metadata.OfType<IEndpointDescriptionMetadata>().Last().Description.ShouldBe("Get an order by ID");
        endpoint.Metadata.OfType<IProducesResponseTypeMetadata>().Select(x => x.StatusCode).ShouldContain(404);
    }

    private static async Task<(ITrackedSession, IScenarioResult)> track(IAlbaHost host, Action<Scenario> configure)
    {
        IScenarioResult result = null!;
        var tracked = await host.ExecuteAndWaitAsync(async () => { result = await host.Scenario(configure); });
        return (tracked, result);
    }
}

// Every request is anonymous
public class NobodyHandler(
    Microsoft.Extensions.Options.IOptionsMonitor<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions> options,
    Microsoft.Extensions.Logging.ILoggerFactory logger, System.Text.Encodings.Web.UrlEncoder encoder)
    : Microsoft.AspNetCore.Authentication.AuthenticationHandler<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<Microsoft.AspNetCore.Authentication.AuthenticateResult> HandleAuthenticateAsync()
        => Task.FromResult(Microsoft.AspNetCore.Authentication.AuthenticateResult.NoResult());
}
