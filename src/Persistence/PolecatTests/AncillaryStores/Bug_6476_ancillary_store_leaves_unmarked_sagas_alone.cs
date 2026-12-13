using IntegrationTests;
using JasperFx.Resources;
using Polecat;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Polecat;
using Wolverine.SqlServer;
using Wolverine.Tracking;

namespace PolecatTests.AncillaryStores;

/// <summary>
///     GH-6476, the Polecat twin of <c>FisherTests.Bug_6476_ancillary_store_leaves_unmarked_sagas_alone</c>. A host
///     whose MAIN message store is SQL Server, with an ancillary Polecat store added by
///     <c>AddPolecatStore&lt;T&gt;().IntegrateWithWolverine()</c>. The ancillary wiring inserts
///     <c>PolecatPersistenceFrameProvider</c> first, and its catch-all claim on every saga chain took a saga with no
///     <c>[PolecatStore]</c> away from the SQL Server store's lightweight saga tables. Codegen then asked for the MAIN
///     store's <c>OutboxedSessionFactory</c>, which a host with no main Polecat store cannot build.
/// </summary>
public class Bug_6476_ancillary_store_leaves_unmarked_sagas_alone : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // The main message store is relational, with lightweight saga storage
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "bug_6476_main");

                // Deliberately NO AddPolecat(...). The only Polecat store is the ancillary one.
                opts.Services.AddPolecatStore<IPc6476Store>(m =>
                    {
                        m.Connection(Servers.SqlServerConnectionString);
                        m.DatabaseSchemaName = "bug_6476_ancillary";
                    })
                    .IntegrateWithWolverine();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<Pc6476PlainSaga>()
                    .IncludeType<Pc6476RoutedSaga>()
                    .IncludeType(typeof(Pc6476PlainSagaStarter));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private IDocumentStore theAncillaryStore => theHost.Services.GetRequiredService<IPc6476Store>();

    [Fact]
    public async Task an_unmarked_saga_is_kept_by_the_main_stores_lightweight_saga_storage()
    {
        var id = Guid.NewGuid().ToString("N");

        // Codegen for this saga chain is what failed: OutboxedSessionFactory could not be resolved
        await theHost.InvokeMessageAndWaitAsync(new StartPc6476Plain(id));
        await theHost.InvokeMessageAndWaitAsync(new TouchPc6476Plain(id));

        var state = await theHost.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(Pc6476PlainSaga).FullName!, id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull();
        state.State.GetProperty("Touches").GetInt32().ShouldBe(1);

        // And it did not land in the ancillary Polecat store
        await using var session = theAncillaryStore.QuerySession();
        (await session.LoadAsync<Pc6476PlainSaga>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task an_unmarked_saga_returned_from_a_plain_handler_is_kept_by_the_main_store()
    {
        // The other way a saga reaches a persistence provider: returned from a handler that is not a saga
        var id = Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new StartPc6476PlainFromHandler(id));
        await theHost.InvokeMessageAndWaitAsync(new TouchPc6476Plain(id));

        var state = await theHost.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(Pc6476PlainSaga).FullName!, id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull();
        state.State.GetProperty("Touches").GetInt32().ShouldBe(1);

        await using var session = theAncillaryStore.QuerySession();
        (await session.LoadAsync<Pc6476PlainSaga>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task a_saga_routed_to_the_ancillary_store_is_still_kept_there()
    {
        var id = Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new StartPc6476Routed(id));

        await using var session = theAncillaryStore.QuerySession();
        (await session.LoadAsync<Pc6476RoutedSaga>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }
}

public interface IPc6476Store : IDocumentStore;

public record StartPc6476Plain(string Id);

public record StartPc6476PlainFromHandler(string Id);

public record TouchPc6476Plain(string Id);

public record StartPc6476Routed(string Id);

public class Pc6476PlainSaga : Wolverine.Saga
{
    public string Id { get; set; } = string.Empty;
    public int Touches { get; set; }

    public static Pc6476PlainSaga Start(StartPc6476Plain command) => new() { Id = command.Id };

    public void Handle(TouchPc6476Plain command) => Touches++;
}

public static class Pc6476PlainSagaStarter
{
    public static Pc6476PlainSaga Handle(StartPc6476PlainFromHandler command) => new() { Id = command.Id };
}

[PolecatStore(typeof(IPc6476Store))]
public class Pc6476RoutedSaga : Wolverine.Saga
{
    public string Id { get; set; } = string.Empty;

    public static Pc6476RoutedSaga Start(StartPc6476Routed command) => new() { Id = command.Id };
}
