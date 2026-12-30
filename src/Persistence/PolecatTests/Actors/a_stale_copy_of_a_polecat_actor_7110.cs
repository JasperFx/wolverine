using JasperFx.Events;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using StaleActorCopies;
using Wolverine;

namespace PolecatTests.Actors;

// GH-7110
public class a_stale_copy_of_a_polecat_document_actor : a_stale_copy_of_a_stored_actor
{
    protected override Task<IHost> startAsync() => StartPolecatAsync("stale_actors_7110", typeof(BarTab));

    internal static async Task<IHost> StartPolecatAsync(string schema, Type actorType)
    {
        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(actorType).IncludeType(typeof(TabNotices));
                PolecatActorHost.Configure(opts, schema, "tabs", 1,
                    configureStore: m => m.Events.StreamIdentity = StreamIdentity.AsString);
            }).StartAsync();

        await host.ResetResourceState();
        return host;
    }
}

public class a_stale_copy_of_an_event_sourced_polecat_actor : a_stale_copy_of_an_actor
{
    protected override Task<IHost> startAsync() =>
        a_stale_copy_of_a_polecat_document_actor.StartPolecatAsync("stale_es_actors_7110", typeof(EventSourcedBarTab));
}
