using Fisher;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Fisher;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace FisherTests.StreamAppend6648;

// GH-6648. The Fisher half of Storage.AppendEvents<T>(): the handlers below are what the Marten and Polecat
// suites run, against a different store. One SQLite file per fixture, as every other Fisher fixture does.
public class stream_append_without_loading_6648 : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("stream_append_6648");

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

    private async Task<Guid> givenProduct(int quantity)
    {
        var id = Guid.NewGuid();
        await using var session = theStore.LightweightSession();
        session.Events.StartStream<FiSaProduct>(id, new FiSaInventoryChanged(quantity));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private async Task<IReadOnlyList<IEvent>> streamOf(Guid id)
    {
        await using var session = theStore.LightweightSession();
        return await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
    }

    private async Task<FiSaProduct?> productOf(Guid id)
    {
        await using var session = theStore.LightweightSession();
        return await session.LoadAsync<FiSaProduct>(id, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task appending_to_a_stream_that_does_not_exist_starts_it_as_the_aggregates_stream()
    {
        var id = Guid.NewGuid();

        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordInventory(id, 5));

        var events = await streamOf(id);
        events.Single().Data.ShouldBeOfType<FiSaInventoryChanged>().Delta.ShouldBe(5);

        await using var session = theStore.LightweightSession();
        var state = await session.Events.FetchStreamStateAsync(id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(FiSaProduct));

        (await productOf(id)).ShouldNotBeNull().Quantity.ShouldBe(5);
    }

    [Fact]
    public async Task appending_to_an_existing_stream()
    {
        var id = await givenProduct(10);

        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordInventory(id, -3));

        var events = await streamOf(id);
        events.Count.ShouldBe(2);
        events[1].Data.ShouldBeOfType<FiSaInventoryChanged>().Delta.ShouldBe(-3);
        (await productOf(id)).ShouldNotBeNull().Quantity.ShouldBe(7);
    }

    [Fact]
    public async Task appending_several_events_keeps_their_order()
    {
        var id = await givenProduct(1);

        await theHost.InvokeMessageAndWaitAsync(new FiSaRestock(id, 4));

        var events = await streamOf(id);
        events.Count.ShouldBe(3);
        events[1].Data.ShouldBeOfType<FiSaInventoryChanged>().Delta.ShouldBe(4);
        events[2].Data.ShouldBeOfType<FiSaRestocked>();
    }

    [Fact]
    public async Task the_append_rides_beside_a_cascaded_message()
    {
        var id = await givenProduct(2);

        var tracked = await theHost.InvokeMessageAndWaitAsync(new FiSaRecordAndNotify(id, 8));

        tracked.Sent.SingleMessage<FiSaInventoryNoticed>().ProductId.ShouldBe(id);

        var events = await streamOf(id);
        events.Count.ShouldBe(2);
        events[1].Data.ShouldBeOfType<FiSaInventoryChanged>().Delta.ShouldBe(8);
    }

    [Fact]
    public async Task several_appends_and_outgoing_messages_from_one_handler()
    {
        var from = await givenProduct(10);
        var to = Guid.NewGuid();

        var tracked = await theHost.InvokeMessageAndWaitAsync(new FiSaMoveStock(from, to, 4));

        tracked.Sent.MessagesOf<FiSaInventoryNoticed>().Select(x => x.ProductId).OrderBy(x => x)
            .ShouldBe(new[] { from, to }.OrderBy(x => x));

        (await productOf(from)).ShouldNotBeNull().Quantity.ShouldBe(6);
        (await productOf(to)).ShouldNotBeNull().Quantity.ShouldBe(4);
    }

    [Fact]
    public async Task the_aggregate_is_never_loaded()
    {
        // Compiles the chain
        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordInventory(Guid.NewGuid(), 1));

        var chain = theHost.GetRuntime().Handlers.ChainFor<FiSaRecordInventory>().ShouldNotBeNull();
        var source = chain.SourceCode.ShouldNotBeNull();

        source.ShouldNotContain("FetchForWriting");
        source.ShouldNotContain("AggregateStream");
        source.ShouldNotContain("LoadAsync");
    }
}

// GH-6648, string keyed streams
public class stream_append_without_loading_by_string_key_6648 : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("stream_append_6648_keyed");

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

    private async Task<IReadOnlyList<IEvent>> streamOf(string key)
    {
        await using var session = theStore.LightweightSession();
        return await session.Events.FetchStreamAsync(key, token: TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task appending_to_a_new_keyed_stream_starts_it()
    {
        var sku = "sku-" + Guid.NewGuid().ToString("N");

        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordKeyedInventory(sku, 3));

        (await streamOf(sku)).Single().Data.ShouldBeOfType<FiSaInventoryChanged>().Delta.ShouldBe(3);

        await using var session = theStore.LightweightSession();
        var state = await session.Events.FetchStreamStateAsync(sku, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(FiSaKeyedProduct));
    }

    [Fact]
    public async Task appending_to_an_existing_keyed_stream()
    {
        var sku = "sku-" + Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordKeyedInventory(sku, 3));

        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordKeyedInventory(sku, 2));

        (await streamOf(sku)).Count.ShouldBe(2);

        await using var session = theStore.LightweightSession();
        (await session.LoadAsync<FiSaKeyedProduct>(sku, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(5);
    }
}

// GH-6648, conjoined tenancy: the append lands in the tenant of the session the message is handled in
public class stream_append_without_loading_tenanted_6648 : IAsyncLifetime
{
    private FisherTestDatabase theDatabase = null!;
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theDatabase = Servers.CreateDatabase("stream_append_6648_tenanted");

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
                        m.Policies.AllDocumentsAreMultiTenanted();
                        m.Events.TenancyStyle = TenancyStyle.Conjoined;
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
    public async Task the_append_lands_in_the_messages_tenant()
    {
        var id = Guid.NewGuid();

        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordInventory(id, 5), "red");
        await theHost.InvokeMessageAndWaitAsync(new FiSaRecordInventory(id, 2), "red");

        await using (var red = theStore.LightweightSession("red"))
        {
            var events = await red.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
            events.Count.ShouldBe(2);
            events.ShouldAllBe(x => x.TenantId == "red");
            (await red.LoadAsync<FiSaProduct>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull()
                .Quantity.ShouldBe(7);
        }

        await using (var blue = theStore.LightweightSession("blue"))
        {
            (await blue.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken)).ShouldBeEmpty();
        }
    }
}

public class FiSaProduct
{
    public Guid Id { get; set; }
    public int Quantity { get; set; }

    public void Apply(FiSaInventoryChanged e) => Quantity += e.Delta;
    public void Apply(FiSaRestocked e) { }
}

public class FiSaKeyedProduct
{
    public string Id { get; set; } = null!;
    public int Quantity { get; set; }

    public void Apply(FiSaInventoryChanged e) => Quantity += e.Delta;
}

public record FiSaInventoryChanged(int Delta);

public record FiSaRestocked;

public record FiSaRecordInventory(Guid ProductId, int Delta);

public record FiSaRestock(Guid ProductId, int Delta);

public record FiSaRecordAndNotify(Guid ProductId, int Delta);

public record FiSaMoveStock(Guid From, Guid To, int Quantity);

public record FiSaInventoryNoticed(Guid ProductId);

public record FiSaRecordKeyedInventory(string Sku, int Delta);

[WolverineIgnore]
public static class FiSaProductHandler
{
    #region sample_stream_append_without_loading_fisher

    // No aggregate parameter: the FiSaProduct is never fetched from the SQLite file
    public static AppendEvents<FiSaProduct> Handle(FiSaRecordInventory command)
        => Storage.AppendEvents<FiSaProduct>(command.ProductId, new FiSaInventoryChanged(command.Delta));

    #endregion

    public static AppendEvents<FiSaProduct> Handle(FiSaRestock command)
        => Storage.AppendEvents<FiSaProduct>(command.ProductId, new FiSaInventoryChanged(command.Delta),
            new FiSaRestocked());

    public static (AppendEvents<FiSaProduct>, FiSaInventoryNoticed) Handle(FiSaRecordAndNotify command)
        => (Storage.AppendEvents<FiSaProduct>(command.ProductId, new FiSaInventoryChanged(command.Delta)),
            new FiSaInventoryNoticed(command.ProductId));

    public static (AppendEvents<FiSaProduct>, AppendEvents<FiSaProduct>, OutgoingMessages) Handle(FiSaMoveStock command)
        => (Storage.AppendEvents<FiSaProduct>(command.From, new FiSaInventoryChanged(-command.Quantity)),
            Storage.AppendEvents<FiSaProduct>(command.To, new FiSaInventoryChanged(command.Quantity)),
            [new FiSaInventoryNoticed(command.From), new FiSaInventoryNoticed(command.To)]);

    public static void Handle(FiSaInventoryNoticed message)
    {
    }
}

[WolverineIgnore]
public static class FiSaKeyedProductHandler
{
    public static AppendEvents<FiSaKeyedProduct> Handle(FiSaRecordKeyedInventory command)
        => Storage.AppendEvents<FiSaKeyedProduct>(command.Sku, new FiSaInventoryChanged(command.Delta));
}
