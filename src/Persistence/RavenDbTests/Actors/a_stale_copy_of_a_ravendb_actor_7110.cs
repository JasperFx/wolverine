using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using StaleActorCopies;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RabbitMQ;
using Wolverine.RavenDb;

namespace RavenDbTests.Actors;

// GH-7110
[Collection("raven")]
public class a_stale_copy_of_a_ravendb_actor : a_stale_copy_of_a_stored_actor
{
    protected override async Task<IHost> startAsync()
    {
        var store = new DatabaseFixture().StartRavenStore();
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<BarTab>().IncludeType(typeof(TabNotices));

                opts.UseRavenDbPersistence();
                opts.Services.AddSingleton(store);

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
                opts.UseActors(actors => actors.GlobalPartitioned(t =>
                    t.UseShardedRabbitQueues($"stale-ravendb-{Guid.NewGuid():N}"[..30], 1)));
            }).StartAsync();

        await host.ResetResourceState();
        return host;
    }
}
