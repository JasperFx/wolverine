using IntegrationTests;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Persistence;
using Wolverine.Polecat;
using Wolverine.Tracking;

namespace PolecatTests.AggregateHandlerWorkflow.StreamAppend6648;

// GH-6648. The Polecat half of Storage.AppendEvents<T>(): the handlers below are what the Marten and Fisher
// suites run, against a different store.
public class stream_append_without_loading_6648 : IAsyncLifetime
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
                    m.DatabaseSchemaName = "stream_append_6648";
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

    private async Task<Guid> givenProduct(int quantity)
    {
        var id = Guid.NewGuid();
        await using var session = theStore.LightweightSession();
        session.Events.StartStream<PcSaProduct>(id, new PcSaInventoryChanged(quantity));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private async Task<IReadOnlyList<IEvent>> streamOf(Guid id)
    {
        await using var session = theStore.LightweightSession();
        return await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
    }

    private async Task<PcSaProduct?> productOf(Guid id)
    {
        await using var session = theStore.LightweightSession();
        return await session.LoadAsync<PcSaProduct>(id, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task appending_to_a_stream_that_does_not_exist_starts_it_as_the_aggregates_stream()
    {
        var id = Guid.NewGuid();

        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordInventory(id, 5));

        var events = await streamOf(id);
        events.Single().Data.ShouldBeOfType<PcSaInventoryChanged>().Delta.ShouldBe(5);

        await using var session = theStore.LightweightSession();
        var state = await session.Events.FetchStreamStateAsync(id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(PcSaProduct));

        (await productOf(id)).ShouldNotBeNull().Quantity.ShouldBe(5);
    }

    [Fact]
    public async Task appending_to_an_existing_stream()
    {
        var id = await givenProduct(10);

        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordInventory(id, -3));

        var events = await streamOf(id);
        events.Count.ShouldBe(2);
        events[1].Data.ShouldBeOfType<PcSaInventoryChanged>().Delta.ShouldBe(-3);
        (await productOf(id)).ShouldNotBeNull().Quantity.ShouldBe(7);
    }

    [Fact]
    public async Task appending_several_events_keeps_their_order()
    {
        var id = await givenProduct(1);

        await theHost.InvokeMessageAndWaitAsync(new PcSaRestock(id, 4));

        var events = await streamOf(id);
        events.Count.ShouldBe(3);
        events[1].Data.ShouldBeOfType<PcSaInventoryChanged>().Delta.ShouldBe(4);
        events[2].Data.ShouldBeOfType<PcSaRestocked>();
    }

    [Fact]
    public async Task the_append_rides_beside_a_cascaded_message()
    {
        var id = await givenProduct(2);

        var tracked = await theHost.InvokeMessageAndWaitAsync(new PcSaRecordAndNotify(id, 8));

        tracked.Sent.SingleMessage<PcSaInventoryNoticed>().ProductId.ShouldBe(id);

        var events = await streamOf(id);
        events.Count.ShouldBe(2);
        events[1].Data.ShouldBeOfType<PcSaInventoryChanged>().Delta.ShouldBe(8);
    }

    [Fact]
    public async Task several_appends_and_outgoing_messages_from_one_handler()
    {
        var from = await givenProduct(10);
        var to = Guid.NewGuid();

        var tracked = await theHost.InvokeMessageAndWaitAsync(new PcSaMoveStock(from, to, 4));

        tracked.Sent.MessagesOf<PcSaInventoryNoticed>().Select(x => x.ProductId).OrderBy(x => x)
            .ShouldBe(new[] { from, to }.OrderBy(x => x));

        (await productOf(from)).ShouldNotBeNull().Quantity.ShouldBe(6);
        (await productOf(to)).ShouldNotBeNull().Quantity.ShouldBe(4);
    }

    [Fact]
    public async Task the_aggregate_is_never_loaded()
    {
        // Compiles the chain
        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordInventory(Guid.NewGuid(), 1));

        var chain = theHost.GetRuntime().Handlers.ChainFor<PcSaRecordInventory>().ShouldNotBeNull();
        var source = chain.SourceCode.ShouldNotBeNull();

        source.ShouldNotContain("FetchForWriting");
        source.ShouldNotContain("AggregateStream");
        source.ShouldNotContain("LoadAsync");
    }
}

// GH-6648, string keyed streams
public class stream_append_without_loading_by_string_key_6648 : IAsyncLifetime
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
                    m.DatabaseSchemaName = "stream_append_6648_keyed";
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

    private async Task<IReadOnlyList<IEvent>> streamOf(string key)
    {
        await using var session = theStore.LightweightSession();
        return await session.Events.FetchStreamAsync(key, token: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task appending_to_a_new_keyed_stream_starts_it()
    {
        var sku = "sku-" + Guid.NewGuid().ToString("N");

        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordKeyedInventory(sku, 3));

        (await streamOf(sku)).Single().Data.ShouldBeOfType<PcSaInventoryChanged>().Delta.ShouldBe(3);

        await using var session = theStore.LightweightSession();
        var state = await session.Events.FetchStreamStateAsync(sku, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(PcSaKeyedProduct));
    }

    [Fact]
    public async Task appending_to_an_existing_keyed_stream()
    {
        var sku = "sku-" + Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordKeyedInventory(sku, 3));

        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordKeyedInventory(sku, 2));

        (await streamOf(sku)).Count.ShouldBe(2);

        await using var session = theStore.LightweightSession();
        (await session.LoadAsync<PcSaKeyedProduct>(sku, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(5);
    }
}

// GH-6648, conjoined tenancy: the append lands in the tenant of the session the message is handled in.
// Document tenancy is store-wide on Polecat and follows Events.TenancyStyle.
public class stream_append_without_loading_tenanted_6648 : IAsyncLifetime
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
                    m.DatabaseSchemaName = "stream_append_6648_tenanted";
                    m.Events.TenancyStyle = TenancyStyle.Conjoined;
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
    public async Task the_append_lands_in_the_messages_tenant()
    {
        var id = Guid.NewGuid();

        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordInventory(id, 5), "red");
        await theHost.InvokeMessageAndWaitAsync(new PcSaRecordInventory(id, 2), "red");

        await using (var red = theStore.LightweightSession(new SessionOptions { TenantId = "red" }))
        {
            var events = await red.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
            events.Count.ShouldBe(2);
            events.ShouldAllBe(x => x.TenantId == "red");
            (await red.LoadAsync<PcSaProduct>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull()
                .Quantity.ShouldBe(7);
        }

        await using (var blue = theStore.LightweightSession(new SessionOptions { TenantId = "blue" }))
        {
            (await blue.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken)).ShouldBeEmpty();
        }
    }
}

public class PcSaProduct
{
    public Guid Id { get; set; }
    public int Quantity { get; set; }

    public void Apply(PcSaInventoryChanged e) => Quantity += e.Delta;
    public void Apply(PcSaRestocked e) { }
}

public class PcSaKeyedProduct
{
    public string Id { get; set; } = null!;
    public int Quantity { get; set; }

    public void Apply(PcSaInventoryChanged e) => Quantity += e.Delta;
}

public record PcSaInventoryChanged(int Delta);

public record PcSaRestocked;

public record PcSaRecordInventory(Guid ProductId, int Delta);

public record PcSaRestock(Guid ProductId, int Delta);

public record PcSaRecordAndNotify(Guid ProductId, int Delta);

public record PcSaMoveStock(Guid From, Guid To, int Quantity);

public record PcSaInventoryNoticed(Guid ProductId);

public record PcSaRecordKeyedInventory(string Sku, int Delta);

[WolverineIgnore]
public static class PcSaProductHandler
{
    #region sample_stream_append_without_loading_polecat

    // No aggregate parameter: the PcSaProduct is never fetched from SQL Server
    public static AppendEvents<PcSaProduct> Handle(PcSaRecordInventory command)
        => Storage.AppendEvents<PcSaProduct>(command.ProductId, new PcSaInventoryChanged(command.Delta));

    #endregion

    public static AppendEvents<PcSaProduct> Handle(PcSaRestock command)
        => Storage.AppendEvents<PcSaProduct>(command.ProductId, new PcSaInventoryChanged(command.Delta),
            new PcSaRestocked());

    public static (AppendEvents<PcSaProduct>, PcSaInventoryNoticed) Handle(PcSaRecordAndNotify command)
        => (Storage.AppendEvents<PcSaProduct>(command.ProductId, new PcSaInventoryChanged(command.Delta)),
            new PcSaInventoryNoticed(command.ProductId));

    public static (AppendEvents<PcSaProduct>, AppendEvents<PcSaProduct>, OutgoingMessages) Handle(PcSaMoveStock command)
        => (Storage.AppendEvents<PcSaProduct>(command.From, new PcSaInventoryChanged(-command.Quantity)),
            Storage.AppendEvents<PcSaProduct>(command.To, new PcSaInventoryChanged(command.Quantity)),
            [new PcSaInventoryNoticed(command.From), new PcSaInventoryNoticed(command.To)]);

    public static void Handle(PcSaInventoryNoticed message)
    {
    }
}

[WolverineIgnore]
public static class PcSaKeyedProductHandler
{
    public static AppendEvents<PcSaKeyedProduct> Handle(PcSaRecordKeyedInventory command)
        => Storage.AppendEvents<PcSaKeyedProduct>(command.Sku, new PcSaInventoryChanged(command.Delta));
}
