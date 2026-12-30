using Fisher;
using JasperFx;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Fisher;
using Wolverine.Sqlite;

namespace FisherTests.Actors;

/// <summary>
///     GH-6359. The Fisher twin of the Marten actor specifications' host: actor state, the actor registry, the reminders
///     and the actor slots' SQLite queues all in one Fisher file. A SQLite file has one writer, so it runs single-node
/// </summary>
internal static class FisherActorHost
{
    public static FisherTestDatabase Configure(WolverineOptions opts, string prefix, string slots, int slotCount,
        Action<ActorOptions>? configure = null, Action<StoreOptions>? configureStore = null)
    {
        var database = Servers.CreateDatabase(prefix);

        opts.Durability.Mode = DurabilityMode.Solo;

        opts.Services.AddFisher(m =>
            {
                m.Connection(database.ConnectionString);
                m.AutoCreateSchemaObjects = AutoCreate.All;
                configureStore?.Invoke(m);
            })
            .ApplyAllDatabaseChangesOnStartup()
            .IntegrateWithWolverine();

        opts.UseActors(actors =>
        {
            actors.GlobalPartitioned(t => t.UseShardedSqliteQueues(slots, slotCount));
            configure?.Invoke(actors);
        });

        opts.Services.AddResourceSetupOnStartup();

        return database;
    }
}
