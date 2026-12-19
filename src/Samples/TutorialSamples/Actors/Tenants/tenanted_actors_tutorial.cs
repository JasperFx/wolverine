using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Weasel.Postgresql;
using Xunit;

namespace TutorialSamples.Actors.Tenants;

public class tenanted_actors_tutorial : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        var connectionString = Servers.PostgresConnectionString;

        // Start from nothing. Wiping the tables under a started host would leave it
        // remembering lots that the registry had already forgotten
        await using (var conn = new NpgsqlConnection(connectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync("lots");
            await conn.DropSchemaAsync("lots_queues");
        }

        var builder = Host.CreateApplicationBuilder(["--environment=Development"]);

        #region sample_tenanted_actors_bootstrapping

        builder.Services.AddMarten(m =>
        {
            m.Connection(connectionString);
            m.DatabaseSchemaName = "lots";

            // Every auction house's lots in one table, told apart by their tenant id
            m.Policies.AllDocumentsAreMultiTenanted();
        }).IntegrateWithWolverine(x => x.TransportSchemaName = "lots_queues");

        builder.UseWolverine(opts =>
        {
            opts.UseActors(actors =>
            {
                actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("lots", 4));
            });
        });

        #endregion

        builder.Services.ConfigureWolverine(opts => opts.OnlyDiscover("TutorialSamples.Actors.Tenants"));
        builder.Services.AddResourceSetupOnStartup();

        theHost = builder.Build();
        await theHost.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    #region sample_sending_to_a_tenants_actor

    private Task sendAsync(object message, string tenantId) => theHost.TrackActivity()
        .IncludeExternalTransports()
        .Timeout(30.Seconds())
        .ExecuteAndWaitAsync(context =>
            context.SendAsync(message, new DeliveryOptions { TenantId = tenantId }).AsTask());

    #endregion

    [Fact]
    public async Task the_same_lot_number_in_two_auction_houses_is_two_actors()
    {
        var token = TestContext.Current.CancellationToken;

        #region sample_same_actor_id_in_two_tenants

        // Both houses have a "lot-1"
        await sendAsync(new OpenLot("lot-1", 100m), "eastside");
        await sendAsync(new OpenLot("lot-1", 5m), "westside");

        // A bid goes to the lot of the tenant it was sent for
        await sendAsync(new BidOnLot("lot-1", "Marge", 150m), "eastside");
        await sendAsync(new BidOnLot("lot-1", "Homer", 20m), "westside");

        var store = theHost.Services.GetRequiredService<IDocumentStore>();

        await using var eastside = store.QuerySession("eastside");
        (await eastside.LoadAsync<Lot>("lot-1", token))!.HighBidder.ShouldBe("Marge");

        await using var westside = store.QuerySession("westside");
        (await westside.LoadAsync<Lot>("lot-1", token))!.HighBidder.ShouldBe("Homer");

        // The tenant is part of the actor's identity: actor://{name}/{tenant}/{id}
        var registry = theHost.Services.GetRequiredService<IActorRegistry>();
        var snapshot = await registry.FindAsync(new Uri("actor://lot/eastside/lot-1"), token);

        // One auction house's lots
        var lots = await registry.QueryAsync(new ActorQuery { Alias = "lot", TenantId = "eastside" }, token);

        #endregion

        // The registry row is written right after the lot's first commit
        for (var i = 0; i < 100 && (snapshot == null || lots.Actors.Count == 0); i++)
        {
            await Task.Delay(100.Milliseconds(), token);
            snapshot = await registry.FindAsync(new Uri("actor://lot/eastside/lot-1"), token);
            lots = await registry.QueryAsync(new ActorQuery { Alias = "lot", TenantId = "eastside" }, token);
        }

        snapshot!.Record.TenantId.ShouldBe("eastside");
        lots.Actors.Single().Uri.ShouldBe("actor://lot/eastside/lot-1");
    }
}
