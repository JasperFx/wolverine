using Fisher;
using FisherTests.StreamAppend6648;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Fisher;
using Wolverine.Tracking;

namespace FisherTests.StreamAppend6668;

// GH-6668. The cross-store guarantee behind Storage.AppendEvents<T>(id, events): the first append for a new id
// starts the stream with T as its aggregate type. Marten pins it under UseMandatoryStreamTypeDeclaration (from
// Marten 10.3.1); Fisher has no mandatory stream type option and its plain append (Quick, its only mode) already
// starts a missing stream, so this runs on Fisher's default settings.
public class stream_append_starts_missing_stream_6668 : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("stream_append_6668");

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(FiSaProductHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddFisher(m =>
                    {
                        m.Connection(theDatabase.ConnectionString);
                        m.AutoCreateSchemaObjects = AutoCreate.All;
                        m.Projections.Snapshot<FiSaProduct>(SnapshotLifecycle.Inline);
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    .IntegrateWithWolverine();
            }).StartAsync();

        theStore = theHost.Services.GetRequiredService<IDocumentStore>();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        theDatabase.Dispose();
    }

    [Fact]
    public async Task the_first_append_starts_the_stream_as_StartStream_would()
    {
        var started = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<FiSaProduct>(started, new FiSaInventoryChanged(1));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var appended = Guid.NewGuid();
        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordInventory(appended, 5));

        await using var query = theStore.LightweightSession();
        var expected = await query.Events.FetchStreamStateAsync(started, TestContext.Current.CancellationToken);
        var state = await query.Events.FetchStreamStateAsync(appended, TestContext.Current.CancellationToken);

        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(FiSaProduct));
        state.AggregateType.ShouldBe(expected.ShouldNotBeNull().AggregateType);
        state.Version.ShouldBe(1);

        (await query.LoadAsync<FiSaProduct>(appended, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(5);
    }

    [Fact]
    public async Task later_appends_go_onto_the_started_stream()
    {
        var id = Guid.NewGuid();

        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordInventory(id, 5));
        await theHost.InvokeMessageAndWaitAsync(new FiSaRestock(id, 3));

        await using var session = theStore.LightweightSession();
        var state = await session.Events.FetchStreamStateAsync(id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().Version.ShouldBe(3);
        state.AggregateType.ShouldBe(typeof(FiSaProduct));

        (await session.LoadAsync<FiSaProduct>(id, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(8);
    }
}

// GH-6668, string keyed streams
public class stream_append_starts_missing_keyed_stream_6668 : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("stream_append_6668_keyed");

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(FiSaKeyedProductHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddFisher(m =>
                    {
                        m.Connection(theDatabase.ConnectionString);
                        m.AutoCreateSchemaObjects = AutoCreate.All;
                        m.Events.StreamIdentity = StreamIdentity.AsString;
                        m.Projections.Snapshot<FiSaKeyedProduct>(SnapshotLifecycle.Inline);
                    })
                    .ApplyAllDatabaseChangesOnStartup()
                    .IntegrateWithWolverine();
            }).StartAsync();

        theStore = theHost.Services.GetRequiredService<IDocumentStore>();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        theDatabase.Dispose();
    }

    [Fact]
    public async Task the_first_append_starts_the_keyed_stream_as_StartStream_would()
    {
        var started = "sku-" + Guid.NewGuid().ToString("N");
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<FiSaKeyedProduct>(started, new FiSaInventoryChanged(1));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var appended = "sku-" + Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordKeyedInventory(appended, 3));
        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordKeyedInventory(appended, 2));

        await using var query = theStore.LightweightSession();
        var expected = await query.Events.FetchStreamStateAsync(started, TestContext.Current.CancellationToken);
        var state = await query.Events.FetchStreamStateAsync(appended, TestContext.Current.CancellationToken);

        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(FiSaKeyedProduct));
        state.AggregateType.ShouldBe(expected.ShouldNotBeNull().AggregateType);
        state.Version.ShouldBe(2);

        (await query.LoadAsync<FiSaKeyedProduct>(appended, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(5);
    }
}
