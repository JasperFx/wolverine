using IntegrationTests;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using PolecatTests.AggregateHandlerWorkflow.StreamAppend6648;
using Shouldly;
using Wolverine;
using Wolverine.Polecat;
using Wolverine.Tracking;

namespace PolecatTests.AggregateHandlerWorkflow.StreamAppend6668;

// GH-6668. The cross-store guarantee behind Storage.AppendEvents<T>(id, events): the first append for a new id
// starts the stream with T as its aggregate type. Marten pins it under UseMandatoryStreamTypeDeclaration (from
// Marten 10.3.1); Polecat has no mandatory stream type option and its plain append (Quick, its only mode) already
// starts a missing stream, so this runs on Polecat's default settings.
public class stream_append_starts_missing_stream_6668 : IAsyncLifetime
{
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PcSaProductHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddPolecat(m =>
                {
                    m.ConnectionString = Servers.SqlServerConnectionString;
                    m.DatabaseSchemaName = "stream_append_6668";
                    m.Projections.Snapshot<PcSaProduct>(SnapshotLifecycle.Inline);
                }).UseLightweightSessions().IntegrateWithWolverine();
            }).StartAsync();

        theStore = theHost.Services.GetRequiredService<IDocumentStore>();
        await ((DocumentStore)theStore).Database.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task the_first_append_starts_the_stream_as_StartStream_would()
    {
        var started = Guid.NewGuid();
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<PcSaProduct>(started, new PcSaInventoryChanged(1));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var appended = Guid.NewGuid();
        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordInventory(appended, 5));

        await using var query = theStore.LightweightSession();
        var expected = await query.Events.FetchStreamStateAsync(started, TestContext.Current.CancellationToken);
        var state = await query.Events.FetchStreamStateAsync(appended, TestContext.Current.CancellationToken);

        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(PcSaProduct));
        state.AggregateType.ShouldBe(expected.ShouldNotBeNull().AggregateType);
        state.Version.ShouldBe(1);

        (await query.LoadAsync<PcSaProduct>(appended, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(5);
    }

    [Fact]
    public async Task later_appends_go_onto_the_started_stream()
    {
        var id = Guid.NewGuid();

        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordInventory(id, 5));
        await theHost.InvokeMessageAndWaitAsync(new PcSaRestock(id, 3));

        await using var session = theStore.LightweightSession();
        var state = await session.Events.FetchStreamStateAsync(id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().Version.ShouldBe(3);
        state.AggregateType.ShouldBe(typeof(PcSaProduct));

        (await session.LoadAsync<PcSaProduct>(id, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(8);
    }
}

// GH-6668, string keyed streams
public class stream_append_starts_missing_keyed_stream_6668 : IAsyncLifetime
{
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(PcSaKeyedProductHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddPolecat(m =>
                {
                    m.ConnectionString = Servers.SqlServerConnectionString;
                    m.DatabaseSchemaName = "stream_append_6668_keyed";
                    m.Events.StreamIdentity = StreamIdentity.AsString;
                    m.Projections.Snapshot<PcSaKeyedProduct>(SnapshotLifecycle.Inline);
                }).UseLightweightSessions().IntegrateWithWolverine();
            }).StartAsync();

        theStore = theHost.Services.GetRequiredService<IDocumentStore>();
        await ((DocumentStore)theStore).Database.ApplyAllConfiguredChangesToDatabaseAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task the_first_append_starts_the_keyed_stream_as_StartStream_would()
    {
        var started = "sku-" + Guid.NewGuid().ToString("N");
        await using (var session = theStore.LightweightSession())
        {
            session.Events.StartStream<PcSaKeyedProduct>(started, new PcSaInventoryChanged(1));
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var appended = "sku-" + Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordKeyedInventory(appended, 3));
        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordKeyedInventory(appended, 2));

        await using var query = theStore.LightweightSession();
        var expected = await query.Events.FetchStreamStateAsync(started, TestContext.Current.CancellationToken);
        var state = await query.Events.FetchStreamStateAsync(appended, TestContext.Current.CancellationToken);

        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(PcSaKeyedProduct));
        state.AggregateType.ShouldBe(expected.ShouldNotBeNull().AggregateType);
        state.Version.ShouldBe(2);

        (await query.LoadAsync<PcSaKeyedProduct>(appended, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(5);
    }
}
