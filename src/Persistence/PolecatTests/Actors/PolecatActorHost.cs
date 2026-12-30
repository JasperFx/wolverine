using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Polecat;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Durability;
using Wolverine.Polecat;
using Wolverine.SqlServer;

namespace PolecatTests.Actors;

/// <summary>
///     GH-6359. The Polecat twin of the Marten actor specifications' host: actor state, the actor registry and the
///     reminders in Polecat's own store, and the actor slots on SQL Server queues in the same database
/// </summary>
internal static class PolecatActorHost
{
    public static void Configure(WolverineOptions opts, string schema, string slots, int slotCount,
        Action<ActorOptions>? configure = null, Action<StoreOptions>? configureStore = null)
    {
        opts.Durability.Mode = DurabilityMode.Solo;

        opts.Services.AddPolecat(m =>
        {
            m.ConnectionString = Servers.SqlServerConnectionString;
            m.DatabaseSchemaName = schema;
            configureStore?.Invoke(m);
        }).IntegrateWithWolverine(w =>
        {
            w.MessageStorageSchemaName = $"{schema}_wolverine";
            w.TransportSchemaName = $"{schema}_queues";
        });

        // The SQL Server queue transport, beside Polecat's message store, for the slots
        opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, $"{schema}_slots",
                $"{schema}_queues", MessageStoreRole.Ancillary)
            .AutoProvision()
            .AutoPurgeOnStartup();

        opts.UseActors(actors =>
        {
            actors.GlobalPartitioned(t => t.UseShardedSqlServerQueues(slots, slotCount));
            configure?.Invoke(actors);
        });

        opts.Services.AddResourceSetupOnStartup();
    }
}
