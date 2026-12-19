using System.Security.Claims;
using Alba;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace TutorialSamples.Filters;

public class FiltersHost : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await TutorialHost.StartWithMartenAsync("tutorial_filters", ["TutorialSamples.Filters"],
            builder => builder.Services.AddSingleton<IReportService, ReportService>(),
            http: FilterConfiguration.Configure);
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public class filters_tutorial(FiltersHost fixture) : IClassFixture<FiltersHost>
{
    private readonly IAlbaHost _host = fixture.Host;

    private static ClaimsPrincipal user(params Claim[] claims) => new(new ClaimsIdentity(claims, "test"));

    [Fact]
    public async Task loading_data()
    {
        var order = new Order { Id = Guid.CreateVersion7(), Name = "Hat" };
        await _host.StoreAsync(order);

        (await _host.GetAsJson<Order>($"/orders/{order.Id}"))!.Name.ShouldBe("Hat");
        await _host.Scenario(x => { x.Get.Url($"/orders/{order.Id}/summary"); x.ContentShouldBe("Hat"); });

        foreach (var suffix in new[] { "", "/name" })
        {
            await _host.Scenario(x =>
            {
                x.Put.Json(new UpdateOrderRequest("Boots" + suffix)).ToUrl($"/orders/{order.Id}{suffix}");
                x.StatusCodeShouldBe(204);
            });
            (await _host.LoadAsync<Order>(order.Id))!.Name.ShouldBe("Boots" + suffix);

            await _host.Scenario(x =>
            {
                x.Put.Json(new UpdateOrderRequest("Boots")).ToUrl($"/orders/{Guid.NewGuid()}{suffix}");
                x.StatusCodeShouldBe(404);
            });
        }
    }

    [Theory]
    [InlineData("/admin/reset")]
    [InlineData("/admin/purge")]
    public async Task api_key(string url)
    {
        await _host.Scenario(x => { x.Post.Url(url); x.StatusCodeShouldBe(401); });
        await _host.Scenario(x =>
        {
            x.Post.Url(url);
            x.WithRequestHeader("X-Api-Key", "secret");
            x.StatusCodeShouldBe(204);
        });
    }

    [Fact]
    public async Task attribute_on_one_method()
    {
        var url = $"/warehouses/{Guid.NewGuid()}";
        await _host.Scenario(x => { x.Delete.Url(url); x.StatusCodeShouldBe(401); });
        await _host.Scenario(x =>
        {
            x.Get.Url(url);
            x.ContentShouldBe("Austin");
            x.Header("X-Audited").SingleValueShouldEqual("true");
        });
    }

    [Fact]
    public async Task stopping_on_the_user()
    {
        await _host.Scenario(x => { x.Post.Url("/orders/import"); x.StatusCodeShouldBe(401); });
        await _host.Scenario(x =>
        {
            x.Post.Url("/orders/import");
            x.ConfigureHttpContext(c => c.User = user());
            x.ContentShouldBe("imported");
        });

        var command = new CancelOrder(Guid.NewGuid());
        await _host.Scenario(x => { x.Post.Json(command).ToUrl("/orders/cancel"); x.StatusCodeShouldBe(403); });
        await _host.Scenario(x =>
        {
            x.Post.Json(command).ToUrl("/orders/cancel");
            x.ConfigureHttpContext(c => c.User = user(new Claim(ClaimTypes.Role, "OrderAdmin")));
            x.StatusCodeShouldBe(204);
        });

        var id = Guid.NewGuid();
        await _host.Scenario(x => { x.Get.Url("/profile"); x.StatusCodeShouldBe(401); });
        await _host.Scenario(x =>
        {
            x.Get.Url("/profile");
            x.ConfigureHttpContext(c => c.User = user(new Claim("sub", id.ToString())));
            x.ContentShouldBe(id.ToString());
        });
    }

    [Fact]
    public async Task after_method_sets_a_header()
    {
        await _host.Scenario(x =>
        {
            x.Get.Url("/custom-header");
            x.Header("X-Custom").SingleValueShouldEqual("value");
        });
    }

    [Fact]
    public async Task configure_method_and_policy()
    {
        await _host.Scenario(x => { x.Get.Url("/timed"); x.ContentShouldBe("how long did I take?"); });
        await _host.Scenario(x =>
        {
            x.Get.Url("/report");
            x.Header("X-Audited").SingleValueShouldEqual("true");
        });
    }
}
