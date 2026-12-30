using ActorTests.Backends;
using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests;

// GH-7117. Only SQLite, with its one writer per file, begins an actor's write transaction when the actor is saved. The
// other databases begin it before the handler, as they do for a saga. See
// ActorTransportTests/a_running_actor_leaves_the_sqlite_file_to_others_7117.cs for SQLite
public class an_actors_transaction_begins_before_its_handler_7117
{
    [Fact]
    public Task on_postgresql() => theTransactionIsOpenAsync(new PostgresqlActors());

    [Fact]
    public Task on_sqlserver() => theTransactionIsOpenAsync(new SqlServerActors());

    private static async Task theTransactionIsOpenAsync(IActorBackend backend)
    {
        var schema = backend.SchemaFor("actors_7117");
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<CounterActor>();
                backend.PersistMessages(opts, schema);
                opts.AddSagaType<CounterActor>();
                opts.UseActors(actors => actors.GlobalPartitioned(t => backend.UseSlots(opts, t, schema, "late", 1)));
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(TestContext.Current.CancellationToken);

        var context = new MessageContext(host.GetRuntime());
        await using var storage = await SagaSupport<Guid, CounterActor>.EnrollAndFetchSagaStorage(context);

        // Made with a transaction that has begun
        storage.ShouldBeOfType<DatabaseSagaStorage<Guid, CounterActor>>();
        context.Transaction.ShouldBeOfType<DatabaseEnvelopeTransaction>();

        await storage.DisposeAsync();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }
}
