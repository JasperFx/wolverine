using Alba;
using InMemoryMediator.Items;
using InMemoryMediator.Shipping;
using InMemoryMediator.Tenancy;
using IntegrationTests;
using Microsoft.AspNetCore.Builder;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using TutorialSamples;
using Wolverine;
using Wolverine.Http;
using Wolverine.Tracking;

namespace InMemoryMediator.Tests;

public class MediatorHost : IAsyncLifetime
{
    public IAlbaHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var connectionString = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString)
            { InitialCatalog = "tutorial_mediator" }.ConnectionString;

        var builder = await InMemoryMediatorProgram.CreateBuilderAsync(
            ["--environment=Development", $"--ConnectionStrings:sqlserver={connectionString}"]);

        string[] namespaces = ["InMemoryMediator.Items", "InMemoryMediator.Reservations", "InMemoryMediator.Tenancy"];
        builder.Services.ConfigureWolverine(opts => opts.OnlyDiscover(namespaces));
        builder.Services.AddControllers().AddApplicationPart(typeof(MediatorHost).Assembly);

        Host = await AlbaHost.For(builder, app =>
        {
            InMemoryMediatorProgram.MapRoutes(app);
            TenantRoutes.MapWithMediator(app);
            app.MapWolverineEndpoints(opts =>
            {
                opts.OnlyDiscover(namespaces);
                opts.TenantId.IsRouteArgumentNamed("tenant");
            });
        });
    }

    public async ValueTask DisposeAsync() => await Host.DisposeAsync();
}

public class mediator_tutorial(MediatorHost fixture) : IClassFixture<MediatorHost>
{
    [Theory]
    [InlineData("/items/create", 200)]
    [InlineData("/items/create-with-response", 200)]
    [InlineData("/items/by-hand", 200)]
    [InlineData("/items", 201)]
    [InlineData("/blue/items/create", 200)]
    public async Task every_way_to_create_an_item(string url, int status)
    {
        var name = $"Shoes {Guid.NewGuid()}";
        var tracked = await fixture.Host.ExecuteAndWaitAsync(() => fixture.Host.Scenario(x =>
        {
            x.Post.Json(new CreateItemCommand(name)).ToUrl(url);
            x.StatusCodeShouldBe(status);
        }));

        // InvokeAsync<ItemCreated>() returns the ItemCreated to the caller instead of publishing it
        var created = tracked.Executed.Envelopes().SingleOrDefault(x => x.Message is ItemCreated);
        (created == null).ShouldBe(url == "/items/create-with-response");
        if (url.StartsWith("/blue")) created!.TenantId.ShouldBe("blue");

        await using var scope = fixture.Host.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ItemsDbContext>();
        var item = await db.Items.SingleAsync(x => x.Name == name, TestContext.Current.CancellationToken);
        if (created != null) ((ItemCreated)created.Message!).Id.ShouldBe(item.Id);
    }

    [Fact]
    public async Task tenant_detection()
    {
        var result = await fixture.Host.Scenario(x => x.Get.Url("/blue/tenant"));
        (await result.ReadAsTextAsync()).ShouldBe("blue");
    }
}

public class plain_mediator
{
    [Fact]
    public async Task without_any_message_storage()
    {
        var builder = TutorialHost.CreateBuilder();
        builder.Host.UseWolverine(opts =>
        {
            opts.OnlyDiscover("InMemoryMediator.Shipping");
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
        });

        await using var host = await AlbaHost.For(builder, _ => { });
        var quote = await host.MessageBus().InvokeAsync<ShippingQuote>(new GetShippingQuote("78701", 4),
            TestContext.Current.CancellationToken);
        quote.Price.ShouldBe(10);
    }
}
