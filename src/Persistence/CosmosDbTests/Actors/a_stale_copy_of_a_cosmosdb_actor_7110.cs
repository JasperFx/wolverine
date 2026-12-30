using JasperFx.Resources;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using StaleActorCopies;
using Wolverine;
using Wolverine.Actors;
using Wolverine.CosmosDb;
using Wolverine.RabbitMQ;

namespace CosmosDbTests.Actors;

// GH-7110. The two forms a saga document has in CosmosDB: in the partition of documents without a partition key, and in
// one of its own
public abstract class a_stale_copy_of_a_cosmosdb_actor(bool partitionById) : a_stale_copy_of_a_stored_actor
{
    private CosmosClient _client = null!;

    protected override async Task<IHost> startAsync()
    {
        // The "cosmosdb" collection's AppFixture has started the emulator and made the container by now
        _client = AppFixture.BuildClient();
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BarTab>().IncludeType(typeof(TabNotices));

                opts.UseCosmosDbPersistence(AppFixture.DatabaseName, cosmos =>
                {
                    if (partitionById) cosmos.PartitionSagasById();
                });
                opts.Services.AddSingleton(_client);

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
                opts.UseActors(actors => actors.GlobalPartitioned(t =>
                    t.UseShardedRabbitQueues($"stale-cosmos-{Guid.NewGuid():N}"[..30], 1)));
            }).StartAsync();

        await host.ResetResourceState();
        return host;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _client.Dispose();
    }
}

[Collection("cosmosdb")]
public class a_stale_copy_of_a_cosmosdb_actor_without_a_partition_key(AppFixture fixture)
    : a_stale_copy_of_a_cosmosdb_actor(false)
{
    private readonly AppFixture _fixture = fixture;
}

[Collection("cosmosdb")]
public class a_stale_copy_of_a_cosmosdb_actor_in_a_partition_of_its_own(AppFixture fixture)
    : a_stale_copy_of_a_cosmosdb_actor(true)
{
    private readonly AppFixture _fixture = fixture;
}
