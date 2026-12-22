using System.Security.Claims;
using System.Text.Encodings.Web;
using Alba;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.FluentValidation;
using Wolverine.Http;
using Wolverine.Http.FluentValidation;

namespace TutorialSamples.Mvc;

public class MvcHost : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await TutorialHost.StartWithMartenAsync("tutorial_mvc", ["TutorialSamples.Mvc"],
            builder =>
            {
                builder.Services.AddScoped<IOrderRepository, OrderRepository>();
                builder.Services.AddSingleton<IProductService, ProductService>();
                builder.Services.AddControllers().AddApplicationPart(typeof(MvcHost).Assembly);
                builder.Services.AddAuthentication("header").AddScheme<AuthenticationSchemeOptions, HeaderUserHandler>("header", null);
                builder.Services.AddAuthorization();
            },
            MvcConfiguration.Wolverine,
            MvcConfiguration.Http,
            app =>
            {
                app.UseAuthentication();
                app.UseAuthorization();
                app.MapControllers();
            });
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public class mvc_tutorial(MvcHost fixture) : IClassFixture<MvcHost>
{
    private readonly IAlbaHost _host = fixture.Host;

    [Fact]
    public async Task crud()
    {
        var created = await _host.Scenario(x =>
        {
            x.Post.Json(new CreateOrderRequest("Hat")).ToUrl("/api/orders");
            x.StatusCodeShouldBe(201);
        });
        var id = (await created.ReadAsJsonAsync<CreationResponse<Guid>>())!.Value;

        (await _host.GetAsJson<Order>($"/api/orders/{id}"))!.ProductName.ShouldBe("Hat");

        await _host.Scenario(x =>
        {
            x.Put.Json(new UpdateOrderRequest("Boots")).ToUrl($"/api/orders/{id}");
            x.StatusCodeShouldBe(204);
        });
        (await _host.LoadAsync<Order>(id))!.ProductName.ShouldBe("Boots");

        await _host.Scenario(x =>
        {
            x.Put.Json(new UpdateOrderRequest("Gloves")).ToUrl($"/api/orders/{id}/name");
            x.StatusCodeShouldBe(204);
        });
        (await _host.LoadAsync<Order>(id))!.ProductName.ShouldBe("Gloves");

        await _host.Scenario(x =>
        {
            x.Delete.Url($"/api/orders/{id}");
            x.StatusCodeShouldBe(204);
        });
        (await _host.LoadAsync<Order>(id)).ShouldBeNull();

        foreach (var url in new[] { $"/api/orders/{id}", $"/api/orders/{id}/name" })
        {
            await _host.Scenario(x =>
            {
                x.Put.Json(new UpdateOrderRequest("Gloves")).ToUrl(url);
                x.StatusCodeShouldBe(404);
            });
        }
    }

    [Fact]
    public async Task model_binding()
    {
        var result = await _host.Scenario(x =>
        {
            x.Get.Url("/api/products/shoes?page=3");
            x.WithRequestHeader("X-Correlation-Id", "abc");
        });
        (await result.ReadAsJsonAsync<ProductSearch>()).ShouldBe(new ProductSearch("shoes", null, "abc", 3, 20));
    }

    [Fact]
    public async Task return_types()
    {
        var order = new Order { Id = Guid.CreateVersion7(), ProductName = "Hat" };
        await _host.StoreAsync(order);
        var url = $"/api/returns/{order.Id}";

        await _host.Scenario(x => { x.Get.Url(url); x.StatusCodeShouldBe(200); });
        await _host.Scenario(x => { x.Get.Url(url + "/details"); x.StatusCodeShouldBe(200); });
        await _host.Scenario(x => { x.Post.Json(new CreateOrderRequest("Hat")).ToUrl("/api/returns"); x.StatusCodeShouldBe(201); });
        await _host.Scenario(x => { x.Post.Url(url + "/archive"); x.StatusCodeShouldBe(202); });
        await _host.Scenario(x =>
        {
            x.Post.Url(url + "/refund");
            x.StatusCodeShouldBe(202);
            x.Header("Location").SingleValueShouldEqual(url + "/refund");
        });
        await _host.Scenario(x => { x.Delete.Url(url); x.StatusCodeShouldBe(204); });
        await _host.Scenario(x => { x.Post.Json(new CreateProduct("Hat")).ToUrl("/api/products"); x.StatusCodeShouldBe(201); });
    }

    [Fact]
    public async Task validation()
    {
        await _host.Scenario(x => { x.Post.Json(new CreateInvoice("", 0)).ToUrl("/api/invoices"); x.StatusCodeShouldBe(400); });
        await _host.Scenario(x => { x.Post.Json(new CreateInvoice("Hat", 1)).ToUrl("/api/invoices"); x.StatusCodeShouldBe(200); });
        await _host.Scenario(x => { x.Post.Json(new CreateShipment(null, 0)).ToUrl("/api/shipments"); x.StatusCodeShouldBe(400); });
        await _host.Scenario(x => { x.Post.Json(new CreateShipment("Austin", 1)).ToUrl("/api/shipments"); x.StatusCodeShouldBe(200); });
    }

    [Fact]
    public async Task middleware_on_the_class()
    {
        foreach (var url in new[] { "/api/admin/reset", "/api/admin/purge" })
        {
            // [Authorize] on the endpoint class
            await _host.Scenario(x => { x.Post.Url(url); x.StatusCodeShouldBe(401); });

            await _host.Scenario(x =>
            {
                x.Post.Url(url);
                x.WithRequestHeader("X-Test-User", "admin");
                x.StatusCodeShouldBe(204);
                x.Header("X-Audited").SingleValueShouldEqual("true");
            });
        }
    }

    [Fact]
    public async Task request_body()
    {
        var result = await _host.Scenario(x => x.Post.Json(new CreateCustomer("Acme")).ToUrl("/api/customers"));
        (await result.ReadAsJsonAsync<Customer>())!.Name.ShouldBe("Acme");

        // No body at all
        await _host.Scenario(x => { x.Post.Url("/api/customers"); x.StatusCodeShouldBe(422); });
    }

    [Fact]
    public async Task controllers_and_wolverine_endpoints_in_one_application()
    {
        var id = Guid.NewGuid();
        await _host.Scenario(x => { x.Get.Url($"/api/legacy-orders/{id}"); x.ContentShouldBe($"Order {id} from a controller"); });
        await _host.Scenario(x => { x.Get.Url("/api/products/shoes"); x.StatusCodeShouldBe(200); });
    }
}

// A request with an X-Test-User header is that user. Any other request is anonymous
public class HeaderUserHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Test-User", out var name)) return Task.FromResult(AuthenticateResult.NoResult());

        var principal = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, name.ToString())], Scheme.Name));
        return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name)));
    }
}
