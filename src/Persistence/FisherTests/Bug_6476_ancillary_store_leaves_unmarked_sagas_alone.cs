using Fisher;
using JasperFx;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Fisher;
using Wolverine.Sqlite;
using Wolverine.Tracking;

namespace FisherTests;

/// <summary>
///     GH-6476. A host whose MAIN message store is relational (SQLite here) and whose only Fisher store is
///     ancillary, added with <c>AddFisherStore&lt;T&gt;().IntegrateWithWolverine()</c>. The ancillary wiring
///     inserts <c>FisherPersistenceFrameProvider</c> first, and its catch-all claim on every saga chain took a
///     saga with no <c>[FisherStore]</c> away from the SQLite store's lightweight saga tables. Codegen then asked
///     for the MAIN store's <c>OutboxedSessionFactory</c>, which a host with no main Fisher store never registers.
/// </summary>
public class Bug_6476_ancillary_store_leaves_unmarked_sagas_alone : IAsyncLifetime
{
    private FisherTestDatabase theMainDatabase = null!;
    private FisherTestDatabase theAncillaryDatabase = null!;
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theMainDatabase = Servers.CreateDatabase("bug_6476_main");
        theAncillaryDatabase = Servers.CreateDatabase("bug_6476_ancillary");

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // The main message store is relational, with lightweight saga storage
                opts.PersistMessagesWithSqlite(theMainDatabase.ConnectionString);

                // Deliberately NO AddFisher(...). The only Fisher store is the ancillary one.
                opts.Services.AddFisherStore<IFi6476Store>(m =>
                    {
                        m.Connection(theAncillaryDatabase.ConnectionString);
                        m.AutoCreateSchemaObjects = AutoCreate.All;
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    .IntegrateWithWolverine();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<Fi6476PlainSaga>()
                    .IncludeType<Fi6476RoutedSaga>()
                    .IncludeType(typeof(Fi6476PlainSagaStarter));
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        theMainDatabase.Dispose();
        theAncillaryDatabase.Dispose();
    }

    private IDocumentStore theAncillaryStore => theHost.Services.GetRequiredService<IFi6476Store>();

    [Fact]
    public async Task an_unmarked_saga_is_kept_by_the_main_stores_lightweight_saga_storage()
    {
        var id = Guid.NewGuid().ToString("N");

        // Codegen for this saga chain is what failed: OutboxedSessionFactory could not be resolved
        await theHost.InvokeMessageAndWaitAsync(new StartFi6476Plain(id));
        await theHost.InvokeMessageAndWaitAsync(new TouchFi6476Plain(id));

        var state = await theHost.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(Fi6476PlainSaga).FullName!, id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull();
        state.State.GetProperty("Touches").GetInt32().ShouldBe(1);

        // And it did not land in the ancillary Fisher store
        await using var session = theAncillaryStore.QuerySession();
        (await session.LoadAsync<Fi6476PlainSaga>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task an_unmarked_saga_returned_from_a_plain_handler_is_kept_by_the_main_store()
    {
        // The other way a saga reaches a persistence provider: returned from a handler that is not a saga
        var id = Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new StartFi6476PlainFromHandler(id));
        await theHost.InvokeMessageAndWaitAsync(new TouchFi6476Plain(id));

        var state = await theHost.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(Fi6476PlainSaga).FullName!, id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull();
        state.State.GetProperty("Touches").GetInt32().ShouldBe(1);

        await using var session = theAncillaryStore.QuerySession();
        (await session.LoadAsync<Fi6476PlainSaga>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task a_saga_routed_to_the_ancillary_store_is_still_kept_there()
    {
        var id = Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new StartFi6476Routed(id));

        await using var session = theAncillaryStore.QuerySession();
        (await session.LoadAsync<Fi6476RoutedSaga>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }
}

public interface IFi6476Store : IDocumentStore;

public record StartFi6476Plain(string Id);

public record StartFi6476PlainFromHandler(string Id);

public record TouchFi6476Plain(string Id);

public record StartFi6476Routed(string Id);

public class Fi6476PlainSaga : Wolverine.Saga
{
    public string Id { get; set; } = string.Empty;
    public int Touches { get; set; }

    public static Fi6476PlainSaga Start(StartFi6476Plain command) => new() { Id = command.Id };

    public void Handle(TouchFi6476Plain command) => Touches++;
}

public static class Fi6476PlainSagaStarter
{
    public static Fi6476PlainSaga Handle(StartFi6476PlainFromHandler command) => new() { Id = command.Id };
}

[FisherStore(typeof(IFi6476Store))]
public class Fi6476RoutedSaga : Wolverine.Saga
{
    public string Id { get; set; } = string.Empty;

    public static Fi6476RoutedSaga Start(StartFi6476Routed command) => new() { Id = command.Id };
}
