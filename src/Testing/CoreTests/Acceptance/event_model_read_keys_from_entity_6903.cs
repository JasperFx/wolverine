using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModel6903;

// GH-6903 (jasperfx#1429). The derived Event Model records which command member each [Entity] parameter is loaded by,
// on the slice's ReadKeys, so a declared keyed read, Reads<Inventories, AddItem>(x => x.ProductId), that the code keys by
// another member is a SourceDisagreement in the merged model and in describe-event-model.
public class event_model_read_keys_from_entity_6903
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    private static EventModelSliceDescriptor sliceOf(HandlerChain chain) => EventModelRoles.ForHandlerChain(chain);

    private static EventModelDescriptor derived(HandlerChain chain)
        => WolverineEventModelSource.FinishModel(new EventModelDescriptor("cart", [sliceOf(chain)]))
            .WithProvenance(EventModelProvenance.Derived);

    private static EventModelDescriptor mergedWithProductIdDeclaration(HandlerChain chain)
    {
        var builder = new EventModelBuilder();
        builder.Command<AddItem>().Reads<Inventories, AddItem>(x => x.ProductId);

        return EventModelDescriptor.Merge("cart",
            [builder.Build("cart").WithProvenance(EventModelProvenance.Declared), derived(chain)]);
    }

    private static EventModelSliceDescriptor addItem(EventModelDescriptor model)
        => model.Slices.Single(x => x.Name == nameof(AddItem));

    private static IEnumerable<HotspotDescriptor> readKeyDisagreements(EventModelSliceDescriptor slice)
        => slice.Hotspots.Where(x => x.Origin == HotspotOrigin.SourceDisagreement && x.Role == EventModelRole.ReadKeys);

    private static HandlerChain byProductId()
        => chainFor<AddItemByProductHandler>(x => AddItemByProductHandler.Handle(null!, null!));

    private static HandlerChain byCartId()
        => chainFor<AddItemByCartHandler>(x => AddItemByCartHandler.Handle(null!, null!));

    [Fact]
    public void the_attribute_argument_is_the_key()
    {
        var slice = sliceOf(byProductId());

        slice.ReadsFrom.ShouldBe([TypeDescriptor.For(typeof(Inventories))]);

        var key = slice.ReadKeys.ShouldHaveSingleItem();
        key.ReadModel.ShouldBe(TypeDescriptor.For(typeof(Inventories)));
        key.Member.ShouldBe(nameof(AddItem.ProductId));
        key.Message.ShouldBe(TypeDescriptor.For(typeof(AddItem)));
    }

    [Fact]
    public void the_conventional_type_name_id_is_the_key_without_an_argument()
    {
        // RestockInventories carries both InventoriesId and Id: [Entity] tries {Type}Id first
        var slice = sliceOf(chainFor<RestockInventoriesHandler>(x => RestockInventoriesHandler.Handle(null!, null!)));

        slice.ReadKeyFor(TypeDescriptor.For(typeof(Inventories))).ShouldBe(nameof(RestockInventories.InventoriesId));
        slice.ReadKeys.ShouldHaveSingleItem().Message.ShouldBe(TypeDescriptor.For(typeof(RestockInventories)));
    }

    [Fact]
    public void a_lone_id_is_the_key_without_an_argument()
    {
        var slice = sliceOf(chainFor<AuditInventoriesHandler>(x => AuditInventoriesHandler.Handle(null!, null!)));

        slice.ReadKeyFor(TypeDescriptor.For(typeof(Inventories))).ShouldBe(nameof(AuditInventories.Id));
    }

    [Fact]
    public void an_identity_from_a_header_is_not_a_command_member()
    {
        var slice = sliceOf(chainFor<AddItemByHeaderHandler>(x => AddItemByHeaderHandler.Handle(null!, null!)));

        slice.ReadsFrom.ShouldBe([TypeDescriptor.For(typeof(Inventories))]);
        slice.ReadKeys.ShouldBeEmpty();
    }

    [Fact]
    public void no_key_when_the_command_carries_none_of_the_names()
    {
        var slice = sliceOf(chainFor<CountInventoriesHandler>(x => CountInventoriesHandler.Handle(null!, null!)));

        slice.ReadsFrom.ShouldBe([TypeDescriptor.For(typeof(Inventories))]);
        slice.ReadKeys.ShouldBeEmpty();
    }

    [Fact]
    public void no_disagreement_when_the_code_keys_the_read_as_declared()
    {
        var slice = addItem(mergedWithProductIdDeclaration(byProductId()));

        slice.ReadKeyFor(TypeDescriptor.For(typeof(Inventories))).ShouldBe(nameof(AddItem.ProductId));
        readKeyDisagreements(slice).ShouldBeEmpty();
    }

    [Fact]
    public void a_disagreement_when_the_code_keys_the_read_by_another_member()
    {
        var slice = addItem(mergedWithProductIdDeclaration(byCartId()));

        // The declared key is the one kept, since it is what the scaffold advises from
        slice.ReadKeyFor(TypeDescriptor.For(typeof(Inventories))).ShouldBe(nameof(AddItem.ProductId));

        var hotspot = readKeyDisagreements(slice).ShouldHaveSingleItem();
        hotspot.Text.ShouldContain("Inventories by ProductId");
        hotspot.Text.ShouldContain("Inventories by CartId");
    }

    [Fact]
    public void describe_event_model_shows_the_disagreement()
    {
        var report = EventModelReport.Plain(mergedWithProductIdDeclaration(byCartId()));

        report.ShouldContain("reads: Inventories by ProductId");
        report.ShouldContain("Inventories by CartId");
    }
}

public record AddItem(Guid CartId, Guid ProductId, int Quantity);

public record RestockInventories(Guid Id, Guid InventoriesId, int Quantity);

public record AuditInventories(Guid Id);

public record CountInventories(string Warehouse);

public record ItemAdded(Guid CartId, Guid ProductId, int Quantity);

public class Inventories
{
    public Guid Id { get; set; }
    public int OnHand { get; set; }
}

[WolverineIgnore]
#region sample_read_key_from_entity
public class AddItemByProductHandler
{
    // The derived Event Model keys this read by AddItem.ProductId, as
    // Reads<Inventories, AddItem>(x => x.ProductId) declares it
    public static ItemAdded Handle(AddItem command, [Entity(nameof(AddItem.ProductId))] Inventories inventories)
        => new(command.CartId, command.ProductId, command.Quantity);
}
#endregion

[WolverineIgnore]
public class AddItemByCartHandler
{
    // Wrong on purpose: the inventories are looked up by the cart
    public static ItemAdded Handle(AddItem command, [Entity(nameof(AddItem.CartId))] Inventories inventories)
        => new(command.CartId, command.ProductId, command.Quantity);
}

[WolverineIgnore]
public class RestockInventoriesHandler
{
    public static void Handle(RestockInventories command, [Entity] Inventories inventories)
    {
    }
}

[WolverineIgnore]
public class AuditInventoriesHandler
{
    public static void Handle(AuditInventories command, [Entity] Inventories inventories)
    {
    }
}

[WolverineIgnore]
public class AddItemByHeaderHandler
{
    public static void Handle(AddItem command, [Entity(FromHeader = "x-inventories-id")] Inventories inventories)
    {
    }
}

[WolverineIgnore]
public class CountInventoriesHandler
{
    public static void Handle(CountInventories command, [Entity] Inventories inventories)
    {
    }
}
