using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Marten;
using Marten.AspNetCore;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Http.Diagnostics;

namespace Wolverine.Http.Tests.Marten.EventModel6670;

// GH-6670 (7.2 rehearsal round 2, B3): the GET `wolverine scaffold` writes for a declared Query<T>() must claim that Query's
// slice. Before, the endpoint was derived as "GET /api/{read-model}/{id}" beside the declared "Get{ReadModel}" -- two
// slices for one GET, and a second scaffold planned a duplicate endpoint on the same route.
public class scaffolded_get_claims_its_query_6670
{
    private static EventModelDescriptor declared()
    {
        var builder = new EventModelBuilder();
        builder.View<ShopCartLines>().From<ShopCartOpened>().From<ShopCartLineAdded>();
        builder.Query<ShopCartLines>().Actor("Customer").FromScreen("Cart").TriggeredBy("Customer opens the cart", TriggerKind.Human);
        return builder.Build("Shop").WithProvenance(EventModelProvenance.Declared);
    }

    private static ScaffoldPlan scaffold(EventModelDescriptor model)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions
        {
            RootNamespace = "Shop",
            EventStore = "marten",
            // The application before the scaffold ran: the endpoint below is the copy of what it writes, not yet there
            ResolveType = descriptor => typeof(ShopCartLines).Assembly.GetTypes()
                .FirstOrDefault(x => x.Namespace == typeof(ShopCartLines).Namespace && x.Name == descriptor.Name &&
                                     x != typeof(ShopCartLinesEndpoint))
        });

    [Fact]
    public void the_scaffolded_get_merges_with_the_declared_query_and_a_second_scaffold_plans_nothing()
    {
        var model = declared();

        // What the first scaffold writes for the Query: the GET that ShopCartLinesEndpoint below is a copy of
        var first = scaffold(model);
        var written = first.Files.Where(x => x.Code.Contains("[WolverineGet(")).ShouldHaveSingleItem().Code;
        written.ShouldContain("public static class ShopCartLinesEndpoint");
        written.ShouldContain("[WolverineGet(\"/api/shop-cart-lines/{id}\")]");
        written.ShouldContain("public static StreamAggregate<ShopCartLines> Get(Guid id, IDocumentSession session) => new(session, id);");

        // The code as Wolverine.HTTP derives it from that endpoint
        var chain = HttpChain.ChainFor(typeof(ShopCartLinesEndpoint), nameof(ShopCartLinesEndpoint.Get));
        var derived = HttpEventModelSource.Describe("Shop", [chain]).WithProvenance(EventModelProvenance.Derived);
        derived.Slices.ShouldHaveSingleItem().Name.ShouldBe("GET /api/shop-cart-lines/{id}");

        // As describe-event-model and scaffold assemble the two: one slice, under the declared name
        var assembled = EventModelDescriptor.Merge("Shop", EventModelSliceAlignment.AlignSliceNames([model, derived]));
        var query = assembled.Slices.Where(x => x.Pattern == SlicePattern.Query).ShouldHaveSingleItem();
        query.Name.ShouldBe("GetShopCartLines");
        query.HandlerType!.Name.ShouldBe(nameof(ShopCartLinesEndpoint));
        assembled.Slices.ShouldNotContain(x => x.Name.StartsWith("GET ", StringComparison.Ordinal));

        // The slice is implemented, so a second scaffold writes no second GET on the same route
        SliceScaffolder.IsDeclaredOnly(query).ShouldBeFalse();
        scaffold(assembled).Files.ShouldNotContain(x => x.Code.Contains("[WolverineGet("));
    }
}

public record ShopCartOpened(Guid ShopCartLinesId);

public record ShopCartLineAdded(Guid ShopCartLinesId, Guid ItemId);

public class ShopCartLines
{
    public Guid Id { get; set; }
}

// Exactly what the scaffold writes for the Query; ignored by discovery so no host in this assembly maps it
[WolverineIgnore]
public static class ShopCartLinesEndpoint
{
    [WolverineGet("/api/shop-cart-lines/{id}")]
    public static StreamAggregate<ShopCartLines> Get(Guid id, IDocumentSession session) => new(session, id);
}
