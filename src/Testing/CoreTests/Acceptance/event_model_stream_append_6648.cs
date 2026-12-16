using JasperFx.Events.EventModeling;
using Wolverine.Attributes;
using Wolverine.Configuration.EventModeling;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Acceptance.EventModel6648;

// GH-6648. Storage.AppendEvents<T>() appends to T's stream without loading T. The derived Event Model has to
// see the same slice it saw when the handler took a [WriteModel] T parameter only to name the stream: T is the
// aggregate written to, and a message cascaded beside the append is still a message.
public class event_model_stream_append_6648
{
    private static HandlerChain chainFor<THandler>(System.Linq.Expressions.Expression<Action<THandler>> expression)
        => HandlerChain.For(expression, new HandlerGraph());

    [Fact]
    public void a_typed_append_names_the_aggregate_it_writes_to()
    {
        var chain = chainFor<RecordInventoryHandler>(x => RecordInventoryHandler.Handle(null!));

        var aggregate = EventModelRoles.AggregatesFor(chain).ShouldHaveSingleItem();
        aggregate.Type.Name.ShouldBe(nameof(Product));
        aggregate.Kind.ShouldBe(AggregateKind.WriteAggregate);

        var slice = EventModelRoles.ForHandlerChain(chain);
        slice.AggregateTypes.Select(x => x.Name).ShouldBe(new[] { nameof(Product) });
    }

    [Fact]
    public void a_typed_append_names_the_same_aggregate_a_write_model_parameter_did()
    {
        var appended = EventModelRoles.ForHandlerChain(
            chainFor<RecordInventoryHandler>(x => RecordInventoryHandler.Handle(null!)));
        var loaded = EventModelRoles.ForHandlerChain(
            chainFor<RecordInventoryThroughWriteModelHandler>(x => RecordInventoryThroughWriteModelHandler.Handle(null!, null)));

        appended.AggregateTypes.Select(x => x.Name).ShouldBe(loaded.AggregateTypes.Select(x => x.Name));
    }

    [Fact]
    public void a_cascaded_message_beside_a_typed_append_is_still_a_message()
    {
        var slice = EventModelRoles.ForHandlerChain(
            chainFor<RecordInventoryAndNotifyHandler>(x => RecordInventoryAndNotifyHandler.Handle(null!)));

        slice.AggregateTypes.Select(x => x.Name).ShouldBe(new[] { nameof(Product) });
        slice.PublishedMessages.Select(x => x.Name).ShouldBe(new[] { nameof(InventoryNoticed) });
        slice.EmittedEvents.Select(x => x.Name).ShouldNotContain(nameof(InventoryNoticed));
    }

    [Fact]
    public void an_untyped_append_still_names_no_aggregate()
    {
        var chain = chainFor<UntypedRecordInventoryHandler>(x => UntypedRecordInventoryHandler.Handle(null!));

        EventModelRoles.AggregatesFor(chain).ShouldBeEmpty();
    }

    [Fact]
    public void the_typed_append_carries_its_aggregate_type()
    {
        var id = Guid.NewGuid();
        var append = Storage.AppendEvents<Product>(id, new InventoryChanged(3));

        append.AggregateType.ShouldBe(typeof(Product));
        append.StreamId.ShouldBe(id);
        append.ExpectedVersion.ShouldBeNull();
        append.Events.Single().ShouldBeOfType<InventoryChanged>();

        var keyed = Storage.AppendEvents<Product>("sku-1", new InventoryChanged(1));
        keyed.StreamKey.ShouldBe("sku-1");
        keyed.AggregateType.ShouldBe(typeof(Product));

        Storage.AppendEvents(id, new InventoryChanged(1)).AggregateType.ShouldBeNull();
    }
}

public record RecordInventory(Guid ProductId, int Delta);

public record InventoryChanged(int Delta);

public record InventoryNoticed(Guid ProductId);

public class Product
{
    public Guid Id { get; set; }
    public int Quantity { get; set; }

    public void Apply(InventoryChanged e) => Quantity += e.Delta;
}

[WolverineIgnore]
public class RecordInventoryHandler
{
    public static AppendEvents<Product> Handle(RecordInventory command)
        => Storage.AppendEvents<Product>(command.ProductId, new InventoryChanged(command.Delta));
}

[WolverineIgnore]
public class RecordInventoryThroughWriteModelHandler
{
    public static InventoryChanged Handle(RecordInventory command, [WriteModel] Product? product)
        => new(command.Delta);
}

[WolverineIgnore]
public class RecordInventoryAndNotifyHandler
{
    public static (AppendEvents<Product>, InventoryNoticed) Handle(RecordInventory command)
        => (Storage.AppendEvents<Product>(command.ProductId, new InventoryChanged(command.Delta)),
            new InventoryNoticed(command.ProductId));
}

[WolverineIgnore]
public class UntypedRecordInventoryHandler
{
    public static AppendEvents Handle(RecordInventory command)
        => Storage.AppendEvents(command.ProductId, new InventoryChanged(command.Delta));
}
