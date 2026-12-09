using Alba;
using IntegrationTests;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Polecat;
using Wolverine.Tracking;

namespace PolecatTests.Sample;

/// <summary>
/// GH-6360. Runs every sample on the Polecat outbox page, and the Polecat twin of MartenTests' SampleController: each
/// one stores a document and publishes a message through <see cref="IPolecatOutbox" />, and the message has to arrive
/// once the document is committed
/// </summary>
public class outbox_samples_end_to_end : IAsyncLifetime
{
    private const string SchemaName = "outbox_samples_6360";

    private IAlbaHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;

            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(CreateOrderLonghandHandler))
                .IncludeType(typeof(OutboxSampleMessageHandler));

            opts.Policies.UseDurableLocalQueues();

            opts.Services.AddResourceSetupOnStartup();
        });

        builder.Services.AddPolecat(m =>
            {
                m.ConnectionString = Servers.SqlServerConnectionString;
                m.DatabaseSchemaName = SchemaName;
            })
            .IntegrateWithWolverine(x => x.MessageStorageSchemaName = SchemaName);

        builder.Services.AddScoped<OrderService>();
        builder.Services.AddControllers();

        theHost = await AlbaHost.For(builder, app =>
        {
            app.MapControllers();
            app.MapOrderMinimalApi();
        });

        await theHost.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
    }

    private async Task<Order> theCreatedOrderAsync(ITrackedSession tracked)
    {
        var created = tracked.Executed.SingleMessage<OrderCreated>();

        await using var query = theHost.Services.GetRequiredService<IDocumentStore>().QuerySession();
        var order = await query.LoadAsync<Order>(created.Id, TestContext.Current.CancellationToken);
        order.ShouldNotBeNull();

        return order;
    }

    [Fact]
    public async Task the_longhand_handler()
    {
        var tracked = await theHost.InvokeMessageAndWaitAsync(new CreateOrderLonghand("handler"));

        (await theCreatedOrderAsync(tracked)).Description.ShouldBe("handler");
    }

    [Fact]
    public async Task the_mvc_controller()
    {
        var tracked = await theHost.ExecuteAndWaitAsync(_ => theHost.Scenario(x =>
        {
            x.Post.Json(new CreateOrder("controller")).ToUrl("/orders/controller");
            x.StatusCodeShouldBeSuccess();
        }));

        (await theCreatedOrderAsync(tracked)).Description.ShouldBe("controller");
    }

    [Fact]
    public async Task the_minimal_api()
    {
        var tracked = await theHost.ExecuteAndWaitAsync(_ => theHost.Scenario(x =>
        {
            x.Post.Json(new CreateOrder("minimal")).ToUrl("/orders/minimal");
            x.StatusCodeShouldBeSuccess();
        }));

        (await theCreatedOrderAsync(tracked)).Description.ShouldBe("minimal");
    }

    [Fact]
    public async Task a_session_the_application_opens_and_enrolls()
    {
        var tracked = await theHost.ExecuteAndWaitAsync(async _ =>
        {
            await using var scope = theHost.Services.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<OrderService>()
                .CreateOrderAsync("enrolled", TestContext.Current.CancellationToken);
        });

        (await theCreatedOrderAsync(tracked)).Description.ShouldBe("enrolled");
    }

    [Fact]
    public async Task the_sample_controller()
    {
        var name = Guid.NewGuid().ToString();

        var tracked = await theHost.ExecuteAndWaitAsync(_ => theHost.Scenario(x =>
        {
            x.Post.Json(new CreateUser(name)).ToUrl("/users");
            x.StatusCodeShouldBeOk();
        }));

        tracked.Executed.SingleMessage<UserCreated>().UserName.ShouldBe(name);

        await using var query = theHost.Services.GetRequiredService<IDocumentStore>().QuerySession();
        (await query.LoadAsync<User>(name, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }
}

public static class OutboxSampleMessageHandler
{
    public static void Handle(OrderCreated message)
    {
    }

    public static void Handle(UserCreated message)
    {
    }
}
