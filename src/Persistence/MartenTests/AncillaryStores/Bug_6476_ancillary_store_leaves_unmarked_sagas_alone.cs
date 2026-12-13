using IntegrationTests;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace MartenTests.AncillaryStores;

/// <summary>
///     GH-6476, the Marten twin of <c>FisherTests.Bug_6476_ancillary_store_leaves_unmarked_sagas_alone</c>. A host
///     whose MAIN message store is PostgreSQL, with an ancillary Marten store added by
///     <c>AddMartenStore&lt;T&gt;().IntegrateWithWolverine()</c>. The ancillary wiring inserts
///     <c>MartenPersistenceFrameProvider</c> first, and its catch-all claim on every saga chain took a saga with no
///     <c>[MartenStore]</c> away from the PostgreSQL store's lightweight saga tables. Codegen then asked for the MAIN
///     store's <c>OutboxedSessionFactory</c>, which a host with no main Marten store cannot build.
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
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "bug_6476_main");

                // Deliberately NO AddMarten(...). The only Marten store is the ancillary one.
                opts.Services.AddMartenStore<IMt6476Store>(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "bug_6476_ancillary";
                        m.Events.DatabaseSchemaName = "bug_6476_ancillary";
                    })
                    .IntegrateWithWolverine();

                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<Mt6476PlainSaga>()
                    .IncludeType<Mt6476RoutedSaga>()
                    .IncludeType(typeof(Mt6476PlainSagaStarter));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private IDocumentStore theAncillaryStore => theHost.Services.GetRequiredService<IMt6476Store>();

    [Fact]
    public async Task an_unmarked_saga_is_kept_by_the_main_stores_lightweight_saga_storage()
    {
        var id = Guid.NewGuid().ToString("N");

        // Codegen for this saga chain is what failed: OutboxedSessionFactory could not be resolved
        await theHost.InvokeMessageAndWaitAsync(new StartMt6476Plain(id));
        await theHost.InvokeMessageAndWaitAsync(new TouchMt6476Plain(id));

        var state = await theHost.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(Mt6476PlainSaga).FullName!, id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull();
        state.State.GetProperty("Touches").GetInt32().ShouldBe(1);

        // And it did not land in the ancillary Marten store
        await using var session = theAncillaryStore.QuerySession();
        (await session.LoadAsync<Mt6476PlainSaga>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task an_unmarked_saga_returned_from_a_plain_handler_is_kept_by_the_main_store()
    {
        // The other way a saga reaches a persistence provider: returned from a handler that is not a saga
        var id = Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new StartMt6476PlainFromHandler(id));
        await theHost.InvokeMessageAndWaitAsync(new TouchMt6476Plain(id));

        var state = await theHost.GetRuntime().SagaStorage
            .ReadSagaAsync(typeof(Mt6476PlainSaga).FullName!, id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull();
        state.State.GetProperty("Touches").GetInt32().ShouldBe(1);

        await using var session = theAncillaryStore.QuerySession();
        (await session.LoadAsync<Mt6476PlainSaga>(id, TestContext.Current.CancellationToken)).ShouldBeNull();
    }

    [Fact]
    public async Task a_saga_routed_to_the_ancillary_store_is_still_kept_there()
    {
        var id = Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new StartMt6476Routed(id));

        await using var session = theAncillaryStore.QuerySession();
        (await session.LoadAsync<Mt6476RoutedSaga>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
    }
}

public interface IMt6476Store : IDocumentStore;

public record StartMt6476Plain(string Id);

public record StartMt6476PlainFromHandler(string Id);

public record TouchMt6476Plain(string Id);

public record StartMt6476Routed(string Id);

public class Mt6476PlainSaga : Wolverine.Saga
{
    public string Id { get; set; } = string.Empty;
    public int Touches { get; set; }

    public static Mt6476PlainSaga Start(StartMt6476Plain command) => new() { Id = command.Id };

    public void Handle(TouchMt6476Plain command) => Touches++;
}

public static class Mt6476PlainSagaStarter
{
    public static Mt6476PlainSaga Handle(StartMt6476PlainFromHandler command) => new() { Id = command.Id };
}

[MartenStore(typeof(IMt6476Store))]
public class Mt6476RoutedSaga : Wolverine.Saga
{
    public string Id { get; set; } = string.Empty;

    public static Mt6476RoutedSaga Start(StartMt6476Routed command) => new() { Id = command.Id };
}
