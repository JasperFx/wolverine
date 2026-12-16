using System.Text.RegularExpressions;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6670;

// GH-6670 (7.2 rehearsal round 2, B3): a declared Query<CartItems>() is named GetCartItems, and the GET the scaffold writes
// for it, at /api/cart-items/{id}, is derived by Wolverine.HTTP as the slice "GET /api/cart-items/{id}". The GET streams its
// view as StreamAggregate<CartItems>, so the join on what a Query reads missed it: the model showed two slices, and a second
// scaffold planned a duplicate GET on the same route. A Query over HTTP now also joins on the route of its GET.
public class event_model_query_claims_its_scaffolded_get_6670
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("board").WithProvenance(EventModelProvenance.Declared);
    }

    private static void cartItems(EventModelBuilder m)
    {
        m.View<CartItems>().From<CartCreated>().From<ItemAdded>();
        m.Query<CartItems>().Actor("Customer").FromScreen("Cart").TriggeredBy("Customer opens the cart", TriggerKind.Human);
    }

    // The slice Wolverine.HTTP derives for a GET endpoint with no request type: named for its verb and route, reading
    // what the endpoint returns -- here the StreamAggregate wrapper, which the read-model join cannot see through
    private static EventModelDescriptor derivedGet(string route, Type returned)
        => new EventModelDescriptor("app",
        [
            EventModelSliceDescriptor.Named($"GET {route}") with
            {
                HandlerType = TypeDescriptor.For(typeof(CartItemsEndpoint)),
                HandlerMethod = "Get",
                TriggerKind = TriggerKind.Http,
                TriggerOrigin = new PublisherOrigin { HttpRoute = route, HttpMethod = "GET", Label = $"GET {route}" },
                Pattern = SlicePattern.Query,
                ReadsFrom = [TypeDescriptor.For(returned)]
            }
        ]).WithProvenance(EventModelProvenance.Derived);

    private static EventModelDescriptor merged(params EventModelDescriptor[] descriptors)
        => EventModelDescriptor.Merge("app", EventModelSliceAlignment.AlignSliceNames(descriptors));

    private static ScaffoldPlan scaffold(EventModelDescriptor model)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions
        {
            RootNamespace = "Shop",
            EventStore = "marten",
            ResolveType = descriptor => typeof(CartItems).Assembly.GetTypes()
                .FirstOrDefault(x => x.Namespace == typeof(CartItems).Namespace && x.Name == descriptor.Name)
        });

    [Fact]
    public void scaffold_then_plan_again_and_nothing_is_planned_for_the_query()
    {
        var model = declared(cartItems);

        // The first scaffold writes the GET for the declared Query
        var first = scaffold(model);
        var endpoint = first.Files.Where(x => x.Code.Contains("[WolverineGet(")).ShouldHaveSingleItem().Code;
        var route = Regex.Match(endpoint, @"\[WolverineGet\(""([^""]+)""\)\]").Groups[1].Value;
        route.ShouldBe("/api/cart-items/{id}");
        endpoint.ShouldContain("StreamAggregate<CartItems>");

        // ... which the code then derives under the name of its route, reading the wrapper it returns
        var assembled = merged(model, derivedGet(route, typeof(StreamAggregate<CartItems>)));

        // One slice, under the declared name, and no longer declared only
        var query = assembled.Slices.Where(x => x.Pattern == SlicePattern.Query).ShouldHaveSingleItem();
        query.Name.ShouldBe("GetCartItems");
        SliceScaffolder.IsDeclaredOnly(query).ShouldBeFalse();
        assembled.Slices.ShouldNotContain(x => x.Name.StartsWith("GET ", StringComparison.Ordinal));

        // A second scaffold plans nothing for it: no duplicate GET on the same route
        var second = scaffold(assembled);
        second.Files.ShouldNotContain(x => x.Code.Contains("[WolverineGet("));
        second.Notices.ShouldNotContain(x => x.Subject == "GetCartItems" && x.Kind == ScaffoldNoticeKind.Wrote);
    }

    [Fact]
    public void a_get_at_the_route_the_query_declares_joins_it()
    {
        var model = declared(m =>
        {
            m.View<CartItems>().From<CartCreated>();
            m.Query<CartItems>().TriggeredBy(TriggerKind.Http);
        });

        // Route parameters compare by position, whatever they are named or constrained by
        var assembled = merged(model, derivedGet("/API/cart-items/{cartId:guid}/", typeof(StreamAggregate<CartItems>)));

        assembled.Slices.Where(x => x.Pattern == SlicePattern.Query).ShouldHaveSingleItem().Name.ShouldBe("GetCartItems");
    }

    [Fact]
    public void a_get_at_another_route_is_left_alone()
    {
        var assembled = merged(declared(cartItems), derivedGet("/api/carts/{id}/items", typeof(StreamAggregate<CartItems>)));

        assembled.Slices.Select(x => x.Name).ShouldContain("GetCartItems");
        assembled.Slices.Select(x => x.Name).ShouldContain("GET /api/carts/{id}/items");
    }

    [Fact]
    public void a_query_handled_as_a_message_has_no_route_to_join_on()
    {
        var model = declared(m => m.Query<CartItems>().TriggeredBy(TriggerKind.MessageHandler));

        EventModelSliceAlignment.GetRouteOf(model.Slices.Single()).ShouldBeNull();
    }

    [Fact]
    public void the_route_of_a_query_named_by_its_route_is_that_route()
    {
        var model = declared(m => m.Query<CartItems>("GET /api/cart-items/{id}").TriggeredBy(TriggerKind.Human));

        EventModelSliceAlignment.GetRouteOf(model.Slices.Single()).ShouldBe("/api/cart-items/{}");
    }
}

public record CartCreated(Guid CartId);

public record ItemAdded(Guid CartId, Guid ItemId);

public class CartItems
{
    public Guid Id { get; set; }
}

// Stands in for a store's StreamAggregate<T> (Marten.AspNetCore and the others), which CoreTests does not reference
public class StreamAggregate<T>;

public static class CartItemsEndpoint
{
    public static StreamAggregate<CartItems> Get(Guid id) => new();
}
