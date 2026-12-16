using System.Text.RegularExpressions;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModelGuardReads;

// The Wolverine 7.2 release rehearsal (finding F10): an HTTP endpoint's refusal guards are written in Validate, which got
// the command and the aggregate but not the documents the endpoint loads with [Entity] -- so "The product is out of stock"
// had no Inventories to decide on, though Post loaded it by the model's read key. Validate now takes every document the
// endpoint loads, by the same type and name with no attribute, and Wolverine passes it the value the endpoint loaded.
public class event_model_scaffold_guard_reads
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Shop").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_guard_reads).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_guard_reads).Namespace && x.Name == descriptor.Name);

    // The code as one line per statement, so a signature reads the same however the 120-column margin wrapped it
    private static string codeOf(EventModelDescriptor model, string file)
    {
        var plan = SliceScaffolder.Plan(model, new SliceScaffoldOptions { RootNamespace = "Shop", ResolveType = resolve, WolverineHttp = true });
        var code = plan.Files.Single(x => x.RelativePath == Path.Combine("Features", file)).Code;
        return Regex.Replace(code, @"\s+", " ").Replace("( ", "(");
    }

    [Fact]
    public void validate_takes_the_document_loaded_by_the_models_read_key()
    {
        var code = codeOf(declared(m => m.Command<AddItem>().TriggeredBy(TriggerKind.Http)
            .Against<Cart>()
            .Reads<Inventories, AddItem>(x => x.ProductId)
            .Emits<ItemAdded>()
            .Refuses("The cart already holds three items")
            .Refuses("The product is out of stock")), "AddItem.cs");

        code.ShouldContain("public static IEnumerable<string> Validate(AddItem command, Cart cart, Inventories? inventories)");
        code.ShouldContain("[Entity(nameof(AddItem.ProductId))] Inventories? inventories");
    }

    [Fact]
    public void validate_takes_a_document_loaded_by_the_id_the_command_carries()
    {
        var code = codeOf(declared(m => m.Command<ApplyCoupon>().TriggeredBy(TriggerKind.Http)
            .Against<Cart>()
            .Reads<Coupon>()
            .Emits<CouponApplied>()
            .Refuses("The coupon has expired")), "ApplyCoupon.cs");

        code.ShouldContain("public static IEnumerable<string> Validate(ApplyCoupon command, Cart cart, Coupon coupon)");
    }

    [Fact]
    public void a_stream_start_has_no_aggregate_to_give_validate_but_still_its_reads()
    {
        var code = codeOf(declared(m => m.Command<AddItem>().TriggeredBy(TriggerKind.Http)
            .StartsStream<Cart>()
            .Reads<Inventories, AddItem>(x => x.ProductId)
            .Emits<ItemAdded>()
            .Refuses("The product is out of stock")), "AddItem.cs");

        code.ShouldContain("public static IEnumerable<string> Validate(AddItem command, Inventories? inventories)");
    }

    [Fact]
    public void no_refusal_no_validate()
        => codeOf(declared(m => m.Command<AddItem>().TriggeredBy(TriggerKind.Http)
            .Against<Cart>()
            .Reads<Inventories, AddItem>(x => x.ProductId)
            .Emits<ItemAdded>()), "AddItem.cs").ShouldNotContain("Validate(");
}

public record AddItem(Guid CartId, Guid ProductId, decimal Price);
public record ItemAdded(Guid CartId, Guid ProductId, decimal Price);
public record ApplyCoupon(Guid CartId, Guid CouponId);
public record CouponApplied(Guid CartId, Guid CouponId);

public class Cart
{
    public Guid Id { get; set; }
}

public class Inventories
{
    public Guid Id { get; set; }
    public int Inventory { get; set; }
}

public class Coupon
{
    public Guid Id { get; set; }
}
