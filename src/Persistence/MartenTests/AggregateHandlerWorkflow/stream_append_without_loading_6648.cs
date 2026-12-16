using IntegrationTests;
using JasperFx;
using JasperFx.Events;
using JasperFx.Events.Projections;
using JasperFx.MultiTenancy;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Tracking;

namespace MartenTests.AggregateHandlerWorkflow.StreamAppend6648;

// GH-6648. Storage.AppendEvents<T>(id, events) appends to an aggregate's stream WITHOUT loading the aggregate:
// no FetchForWriting, no expected version, the stream started if it does not exist yet. PolecatTests and
// FisherTests run the same handlers against their own stores.
public class stream_append_without_loading_6648 : IAsyncLifetime
{
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SaProductHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "stream_append_6648";
                    m.Projections.Snapshot<SaProduct>(SnapshotLifecycle.Inline);
                }).IntegrateWithWolverine().UseLightweightSessions();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        theStore = theHost.DocumentStore();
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
        session.Events.StartStream<SaProduct>(id, new SaInventoryChanged(quantity));
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        return id;
    }

    private async Task<IReadOnlyList<IEvent>> streamOf(Guid id)
    {
        await using var session = theStore.LightweightSession();
        return await session.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
    }

    private async Task<SaProduct?> productOf(Guid id)
    {
        await using var session = theStore.LightweightSession();
        return await session.LoadAsync<SaProduct>(id, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task appending_to_a_stream_that_does_not_exist_starts_it_as_the_aggregates_stream()
    {
        var id = Guid.NewGuid();

        await theHost.InvokeMessageAndWaitAsync(new SaRecordInventory(id, 5));

        var events = await streamOf(id);
        events.Single().Data.ShouldBeOfType<SaInventoryChanged>().Delta.ShouldBe(5);

        await using var session = theStore.LightweightSession();
        var state = await session.Events.FetchStreamStateAsync(id, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(SaProduct));

        // and the inline snapshot of the aggregate was built from it
        (await productOf(id)).ShouldNotBeNull().Quantity.ShouldBe(5);
    }

    [Fact]
    public async Task appending_to_an_existing_stream()
    {
        var id = await givenProduct(10);

        await theHost.InvokeMessageAndWaitAsync(new SaRecordInventory(id, -3));

        var events = await streamOf(id);
        events.Count.ShouldBe(2);
        events[1].Data.ShouldBeOfType<SaInventoryChanged>().Delta.ShouldBe(-3);
        (await productOf(id)).ShouldNotBeNull().Quantity.ShouldBe(7);
    }

    [Fact]
    public async Task appending_several_events_keeps_their_order()
    {
        var id = await givenProduct(1);

        await theHost.InvokeMessageAndWaitAsync(new SaRestock(id, 4));

        var events = await streamOf(id);
        events.Count.ShouldBe(3);
        events[1].Data.ShouldBeOfType<SaInventoryChanged>().Delta.ShouldBe(4);
        events[2].Data.ShouldBeOfType<SaRestocked>();
    }

    [Fact]
    public async Task the_append_rides_beside_a_cascaded_message()
    {
        var id = await givenProduct(2);

        var tracked = await theHost.InvokeMessageAndWaitAsync(new SaRecordAndNotify(id, 8));

        tracked.Sent.SingleMessage<SaInventoryNoticed>().ProductId.ShouldBe(id);

        var events = await streamOf(id);
        events.Count.ShouldBe(2);
        events[1].Data.ShouldBeOfType<SaInventoryChanged>().Delta.ShouldBe(8);
    }

    [Fact]
    public async Task several_appends_and_outgoing_messages_from_one_handler()
    {
        var from = await givenProduct(10);
        var to = Guid.NewGuid();

        var tracked = await theHost.InvokeMessageAndWaitAsync(new SaMoveStock(from, to, 4));

        tracked.Sent.MessagesOf<SaInventoryNoticed>().Select(x => x.ProductId).OrderBy(x => x)
            .ShouldBe(new[] { from, to }.OrderBy(x => x));

        (await productOf(from)).ShouldNotBeNull().Quantity.ShouldBe(6);
        (await productOf(to)).ShouldNotBeNull().Quantity.ShouldBe(4);
    }

    [Fact]
    public async Task the_aggregate_is_never_loaded()
    {
        // Compiles the chain
        await theHost.InvokeMessageAndWaitAsync(new SaRecordInventory(Guid.NewGuid(), 1));

        var chain = theHost.GetRuntime().Handlers.ChainFor<SaRecordInventory>().ShouldNotBeNull();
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
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SaKeyedProductHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "stream_append_6648_keyed";
                    m.Events.StreamIdentity = StreamIdentity.AsString;
                    m.Projections.Snapshot<SaKeyedProduct>(SnapshotLifecycle.Inline);
                }).IntegrateWithWolverine().UseLightweightSessions();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        theStore = theHost.DocumentStore();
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

        await theHost.InvokeMessageAndWaitAsync(new SaRecordKeyedInventory(sku, 3));

        (await streamOf(sku)).Single().Data.ShouldBeOfType<SaInventoryChanged>().Delta.ShouldBe(3);

        await using var session = theStore.LightweightSession();
        var state = await session.Events.FetchStreamStateAsync(sku, TestContext.Current.CancellationToken);
        state.ShouldNotBeNull().AggregateType.ShouldBe(typeof(SaKeyedProduct));
    }

    [Fact]
    public async Task appending_to_an_existing_keyed_stream()
    {
        var sku = "sku-" + Guid.NewGuid().ToString("N");
        await theHost.InvokeMessageAndWaitAsync(new SaRecordKeyedInventory(sku, 3));

        await theHost.InvokeMessageAndWaitAsync(new SaRecordKeyedInventory(sku, 2));

        var events = await streamOf(sku);
        events.Count.ShouldBe(2);

        await using var session = theStore.LightweightSession();
        (await session.LoadAsync<SaKeyedProduct>(sku, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().Quantity.ShouldBe(5);
    }
}

// GH-6648, conjoined tenancy: the append lands in the tenant of the session the message is handled in
public class stream_append_without_loading_tenanted_6648 : IAsyncLifetime
{
    private IHost theHost = null!;
    private IDocumentStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(SaProductHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions();
                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "stream_append_6648_tenanted";
                    m.Events.TenancyStyle = TenancyStyle.Conjoined;
                    m.Policies.AllDocumentsAreMultiTenanted();
                    m.Projections.Snapshot<SaProduct>(SnapshotLifecycle.Inline);
                }).IntegrateWithWolverine().UseLightweightSessions();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        theStore = theHost.DocumentStore();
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

        await theHost.InvokeMessageAndWaitAsync(new SaRecordInventory(id, 5), "red");
        await theHost.InvokeMessageAndWaitAsync(new SaRecordInventory(id, 2), "red");

        await using (var red = theStore.LightweightSession("red"))
        {
            var events = await red.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken);
            events.Count.ShouldBe(2);
            events.ShouldAllBe(x => x.TenantId == "red");
            (await red.LoadAsync<SaProduct>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull().Quantity.ShouldBe(7);
        }

        await using (var blue = theStore.LightweightSession("blue"))
        {
            (await blue.Events.FetchStreamAsync(id, token: TestContext.Current.CancellationToken)).ShouldBeEmpty();
        }
    }
}

public class SaProduct
{
    public Guid Id { get; set; }
    public int Quantity { get; set; }

    public void Apply(SaInventoryChanged e) => Quantity += e.Delta;
    public void Apply(SaRestocked e) { }
}

public class SaKeyedProduct
{
    public string Id { get; set; } = null!;
    public int Quantity { get; set; }

    public void Apply(SaInventoryChanged e) => Quantity += e.Delta;
}

public record SaInventoryChanged(int Delta);

public record SaRestocked;

public record SaRecordInventory(Guid ProductId, int Delta);

public record SaRestock(Guid ProductId, int Delta);

public record SaRecordAndNotify(Guid ProductId, int Delta);

public record SaMoveStock(Guid From, Guid To, int Quantity);

public record SaInventoryNoticed(Guid ProductId);

public record SaRecordKeyedInventory(string Sku, int Delta);

// [WolverineIgnore] because these throw at BOOTSTRAP when no event store is registered, and this is a
// shared test assembly; the tests above include them explicitly instead.
[WolverineIgnore]
public static class SaProductHandler
{
    #region sample_stream_append_without_loading_marten

    // Records what the warehouse system reported. Nothing about the decision needs the Product's
    // current state, so it is never loaded: the event goes straight onto the Product's stream
    public static AppendEvents<SaProduct> Handle(SaRecordInventory command)
        => Storage.AppendEvents<SaProduct>(command.ProductId, new SaInventoryChanged(command.Delta));

    #endregion

    public static AppendEvents<SaProduct> Handle(SaRestock command)
        => Storage.AppendEvents<SaProduct>(command.ProductId, new SaInventoryChanged(command.Delta), new SaRestocked());

    #region sample_stream_append_beside_other_return_values

    // An append and a cascaded message
    public static (AppendEvents<SaProduct>, SaInventoryNoticed) Handle(SaRecordAndNotify command)
        => (Storage.AppendEvents<SaProduct>(command.ProductId, new SaInventoryChanged(command.Delta)),
            new SaInventoryNoticed(command.ProductId));

    // Two streams appended to, plus outgoing messages
    public static (AppendEvents<SaProduct>, AppendEvents<SaProduct>, OutgoingMessages) Handle(SaMoveStock command)
        => (Storage.AppendEvents<SaProduct>(command.From, new SaInventoryChanged(-command.Quantity)),
            Storage.AppendEvents<SaProduct>(command.To, new SaInventoryChanged(command.Quantity)),
            [new SaInventoryNoticed(command.From), new SaInventoryNoticed(command.To)]);

    #endregion

    public static void Handle(SaInventoryNoticed message)
    {
    }
}

[WolverineIgnore]
public static class SaKeyedProductHandler
{
    #region sample_stream_append_without_loading_by_string_key

    // A stream identified by a string key
    public static AppendEvents<SaKeyedProduct> Handle(SaRecordKeyedInventory command)
        => Storage.AppendEvents<SaKeyedProduct>(command.Sku, new SaInventoryChanged(command.Delta));

    #endregion
}
