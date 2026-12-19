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
        _host = await start("TutorialSamples.MinimalApi");
        _firstVersion = await start("TutorialSamples.MinimalApi.FirstVersion");
    }

    private static Task<IAlbaHost> start(string ns) => TutorialHost.StartWithMartenAsync("tutorial_minimal", [ns],
        builder =>
        {
            builder.Services.AddScoped<IOrderRepository, OrderRepository>();
            builder.Services.AddAuthentication("none").AddScheme<Microsoft.AspNetCore.Authentication.AuthenticationSchemeOptions, NobodyHandler>("none", null);
            builder.Services.AddAuthorization(x => x.AddPolicy("AdminPolicy", p => p.RequireRole("Admin")));
        },
        http: Configuration.PolicyForNamespace,
        routes: app =>
        {
            app.UseAuthentication();
            app.UseAuthorization();
            if (ns == "TutorialSamples.MinimalApi") Configuration.MapToHandlers(app);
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
