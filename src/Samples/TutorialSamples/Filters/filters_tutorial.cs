using System.Collections.Concurrent;
using System.Security.Claims;
using Alba;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;

namespace TutorialSamples.Filters;

public class FiltersHost : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    // Every message the application logs
    public ConcurrentQueue<string> Logs { get; } = new();

    public async ValueTask InitializeAsync()
    {
        Host = await TutorialHost.StartWithMartenAsync("tutorial_filters", ["TutorialSamples.Filters"],
            builder =>
            {
                builder.Services.AddSingleton<IReportService, ReportService>();
                builder.Logging.AddProvider(new RecordingLoggerProvider(Logs));
            },
            http: FilterConfiguration.Configure);
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public class RecordingLoggerProvider(ConcurrentQueue<string> logs) : ILoggerProvider, ILogger
{
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter) => logs.Enqueue(formatter(state, exception));

    public void Dispose()
    {
    }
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
    public async Task exception_becomes_a_404()
    {
        await _host.StoreAsync(new Order { Id = Guid.CreateVersion7(), Name = "Scarf" });

        (await _host.GetAsJson<Order>("/orders/named/Scarf"))!.Name.ShouldBe("Scarf");
        await _host.Scenario(x => { x.Get.Url("/orders/named/Nothing"); x.StatusCodeShouldBe(404); });
    }

    [Fact]
    public async Task finally_of_a_middleware_class_runs_before_its_on_exception()
    {
        RecordingMiddleware.Calls.Clear();

        await _host.Scenario(x => { x.Get.Url("/throws"); x.StatusCodeShouldBe(422); });

        // The Finally of a middleware class is its own try/finally inside of the try/catch
        RecordingMiddleware.Calls.ShouldBe(["Before", "Endpoint", "Finally", "OnException"]);
    }

    [Fact]
    public async Task on_exception_runs_before_finally_on_the_endpoint_class()
    {
        InlineThrowingEndpoint.Calls.Clear();

        await _host.Scenario(x => { x.Get.Url("/throws/inline"); x.StatusCodeShouldBe(422); });

        InlineThrowingEndpoint.Calls.ShouldBe(["Endpoint", "OnException", "Finally"]);
    }

    [Fact]
    public async Task global_middleware_is_on_every_endpoint()
    {
        fixture.Logs.Clear();

        await _host.Scenario(x => x.Get.Url("/custom-header"));

        fixture.Logs.ShouldContain("Executing /custom-header");
    }

    [Fact]
    public async Task configure_method_and_policy()
    {
        await _host.Scenario(x =>
        {
            x.Get.Url("/timed");
            x.ContentShouldBe("how long did I take?");
            x.Header("X-Audited").SingleValueShouldEqual("true");
            x.Header("X-Custom").SingleValueShouldEqual("value");
        });
        await _host.Scenario(x =>
        {
            x.Get.Url("/report");
            x.Header("X-Audited").SingleValueShouldEqual("true");
        });
    }
}
