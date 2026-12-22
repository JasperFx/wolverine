using JasperFx;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Marten;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Configuration.EventModeling;
using Wolverine.Http.Diagnostics;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Runtime;

namespace Wolverine.Http.Tests;

// GH-6903 (jasperfx#1429). An HTTP endpoint's [Entity] parameter keys its read by the request body's member as a message
// handler's does, so a declared keyed read the endpoint keys differently is a SourceDisagreement. A name the route
// supplies is looked up there first, so it is no member of the request body and records no key.
public class event_model_read_keys_from_entity_6903 : IAsyncLifetime
{
    private WebApplication theApp = null!;
    private HttpGraph theGraph = null!;

    public ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);

        // [Entity] needs a store to build its chain. Marten points at an unreachable database (nothing listens on port
        // 9999): the host is never started, so nothing connects.
        builder.Services.AddMarten(opts =>
        {
            opts.Connection(
                "Host=localhost;Port=9999;Database=does_not_exist;Username=nobody;Password=nobody;Timeout=2;Command Timeout=2");
        }).IntegrateWithWolverine();

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.Discovery.DisableConventionalDiscovery();
        });
        builder.Services.AddWolverineHttp();

        theApp = builder.Build();
        var runtime = theApp.Services.GetRequiredService<IWolverineRuntime>();
        theGraph = new HttpGraph(runtime.Options, theApp.Services.GetRequiredService<IServiceContainer>());

        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        await theApp.DisposeAsync();
    }

    private EventModelSliceDescriptor sliceOf<T>(System.Linq.Expressions.Expression<Action<T>> expression)
        => HttpEventModelSource.ForChain(HttpChain.ChainFor(expression, theGraph));

    private static readonly TypeDescriptor Stock = TypeDescriptor.For(typeof(Stock6903));

    private static EventModelSliceDescriptor merged(EventModelSliceDescriptor derived)
    {
        var builder = new EventModelBuilder();
        builder.Command<AddStockItem>().Reads<Stock6903, AddStockItem>(x => x.ProductId);

        var model = EventModelDescriptor.Merge("stock",
        [
            builder.Build("stock").WithProvenance(EventModelProvenance.Declared),
            WolverineEventModelSource.FinishModel(new EventModelDescriptor("stock", [derived]))
                .WithProvenance(EventModelProvenance.Derived)
        ]);

        return model.Slices.Single(x => x.Name == nameof(AddStockItem));
    }

    private static IEnumerable<HotspotDescriptor> readKeyDisagreements(EventModelSliceDescriptor slice)
        => slice.Hotspots.Where(x => x.Origin == HotspotOrigin.SourceDisagreement && x.Role == EventModelRole.ReadKeys);

    [Fact]
    public void the_attribute_argument_names_the_request_body_member()
    {
        var slice = sliceOf<StockEndpoints6903>(x => StockEndpoints6903.AddByProduct(null!, null!));

        slice.ReadsFrom.ShouldBe([Stock]);
        var key = slice.ReadKeys.ShouldHaveSingleItem();
        key.Member.ShouldBe(nameof(AddStockItem.ProductId));
        key.Message.ShouldBe(TypeDescriptor.For(typeof(AddStockItem)));
    }

    [Fact]
    public void the_conventional_type_name_id_on_the_request_body()
    {
        var slice = sliceOf<StockEndpoints6903>(x => StockEndpoints6903.Restock(null!, null!));

        slice.ReadKeyFor(Stock).ShouldBe(nameof(RestockStock.Stock6903Id));
    }

    [Fact]
    public void a_lone_id_on_the_request_body()
    {
        var slice = sliceOf<StockEndpoints6903>(x => StockEndpoints6903.Audit(null!, null!));

        slice.ReadKeyFor(Stock).ShouldBe(nameof(AuditStock.Id));
    }

    [Fact]
    public void a_name_the_route_supplies_is_not_a_request_body_member()
    {
        var slice = sliceOf<StockEndpoints6903>(x => StockEndpoints6903.Count(null!, null!));

        slice.ReadsFrom.ShouldBe([Stock]);
        slice.ReadKeys.ShouldBeEmpty();
    }

    [Fact]
    public void no_disagreement_when_the_endpoint_keys_the_read_as_declared()
    {
        var slice = merged(sliceOf<StockEndpoints6903>(x => StockEndpoints6903.AddByProduct(null!, null!)));

        readKeyDisagreements(slice).ShouldBeEmpty();
    }

    [Fact]
    public void a_disagreement_when_the_endpoint_keys_the_read_by_another_member()
    {
        var slice = merged(sliceOf<StockEndpoints6903>(x => StockEndpoints6903.AddByCart(null!, null!)));

        slice.ReadKeyFor(Stock).ShouldBe(nameof(AddStockItem.ProductId));
        var hotspot = readKeyDisagreements(slice).ShouldHaveSingleItem();
        hotspot.Text.ShouldContain("Stock6903 by ProductId");
        hotspot.Text.ShouldContain("Stock6903 by CartId");
    }
}

public record AddStockItem(Guid CartId, Guid ProductId);

public record RestockStock(Guid Id, Guid Stock6903Id, int Quantity);

public record AuditStock(Guid Id);

public record CountStock(Guid Stock6903Id, string Counter);

public class Stock6903
{
    public Guid Id { get; set; }
}

// Built by hand with HttpChain.ChainFor against a host that is never started, so never discovered
[WolverineIgnore]
public class StockEndpoints6903
{
    [WolverinePost("/api/stock-6903/by-product")]
    public static void AddByProduct(AddStockItem command, [Entity(nameof(AddStockItem.ProductId))] Stock6903 stock)
    {
    }

    [WolverinePost("/api/stock-6903/by-cart")]
    public static void AddByCart(AddStockItem command, [Entity(nameof(AddStockItem.CartId))] Stock6903 stock)
    {
    }

    [WolverinePost("/api/stock-6903/restock")]
    public static void Restock(RestockStock command, [Entity] Stock6903 stock)
    {
    }

    [WolverinePost("/api/stock-6903/audit")]
    public static void Audit(AuditStock command, [Entity] Stock6903 stock)
    {
    }

    [WolverinePost("/api/stock-6903/{stock6903Id}/count")]
    public static void Count(CountStock command, [Entity] Stock6903 stock)
    {
    }
}
