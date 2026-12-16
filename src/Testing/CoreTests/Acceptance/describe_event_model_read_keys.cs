using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace CoreTests.Acceptance.DescribeEventModelReadKeys;

// The Wolverine 7.2 release rehearsal (finding F13): a read the model keys -- Reads<Inventories, AddItem>(x => x.ProductId),
// JasperFx 3.27 -- printed as "reads: Inventories", the key the scaffold writes [Entity(nameof(AddItem.ProductId))] from
// nowhere to be seen. The report says which member picks the record.
public class describe_event_model_read_keys
{
    private static string reportOf(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        var model = builder.Build("Shop").WithProvenance(EventModelProvenance.Declared);
        return EventModelReport.Plain(model).ReplaceLineEndings("\n");
    }

    [Fact]
    public void a_keyed_read_names_the_member_that_picks_the_record()
        => reportOf(m => m.Command<AddItem>().TriggeredBy(TriggerKind.MessageHandler)
                .Against<Cart>().Reads<Inventories, AddItem>(x => x.ProductId).Emits<ItemAdded>())
            .ShouldContain("reads: Inventories by ProductId\n");

    [Fact]
    public void a_read_with_no_key_reads_as_before()
        => reportOf(m => m.Command<SubmitCart>().TriggeredBy(TriggerKind.MessageHandler)
                .Against<Cart>().Reads<Inventories>().Emits<CartSubmitted>())
            .ShouldContain("reads: Inventories\n");

    [Fact]
    public void keyed_and_unkeyed_reads_side_by_side()
        => reportOf(m => m.Command<AddItem>().TriggeredBy(TriggerKind.MessageHandler)
                .Against<Cart>()
                .Reads<Inventories, AddItem>(x => x.ProductId)
                .Reads<Coupons>()
                .Emits<ItemAdded>())
            .ShouldContain("reads: Inventories by ProductId, Coupons\n");
}

public record AddItem(Guid CartId, Guid ProductId);
public record ItemAdded(Guid CartId, Guid ProductId);
public record SubmitCart(Guid CartId);
public record CartSubmitted(Guid CartId);

public class Cart
{
    public Guid Id { get; set; }
}

public class Inventories
{
    public Guid Id { get; set; }
}

public class Coupons
{
    public Guid Id { get; set; }
}
