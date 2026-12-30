using JasperFx.Events;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using StaleActorCopies;
using Wolverine;

namespace FisherTests.Actors;

// GH-7110
public class a_stale_copy_of_a_fisher_document_actor : a_stale_copy_of_a_stored_actor
{
    private FisherTestDatabase? _database;

    protected override async Task<IHost> startAsync()
    {
        (var host, _database) = await StartFisherAsync("stale_actors_7110", typeof(BarTab));
        return host;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _database?.Dispose();
    }

    internal static async Task<(IHost, FisherTestDatabase)> StartFisherAsync(string schema, Type actorType)
    {
        FisherTestDatabase database = null!;
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(actorType).IncludeType(typeof(TabNotices));
                database = FisherActorHost.Configure(opts, schema, "tabs", 1,
                    configureStore: m => m.Events.StreamIdentity = StreamIdentity.AsString);
            }).StartAsync();

        await host.ResetResourceState();
        return (host, database);
    }
}

public class a_stale_copy_of_an_event_sourced_fisher_actor : a_stale_copy_of_an_actor
{
    private FisherTestDatabase? _database;

    protected override async Task<IHost> startAsync()
    {
        (var host, _database) =
            await a_stale_copy_of_a_fisher_document_actor.StartFisherAsync("stale_es_actors_7110", typeof(EventSourcedBarTab));
        return host;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        _database?.Dispose();
    }
}
