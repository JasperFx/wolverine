using CoreTests.Acceptance.EventModel4832;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModelStartsOrAppends;

// The Wolverine 7.2 release rehearsal (finding F5): a slice that starts its stream when it is missing and appends to it
// when it exists -- a cart that begins with its first item -- was scaffolded as a StartStream, which collides on the
// second call, and every such slice was a hand edit. JasperFx 3.28's StartsOrAppendsTo<T>() declares it, and the
// scaffold writes a nullable write model: the first append starts the stream, and the creation events go first only
// when there is no stream yet.
public class event_model_scaffold_starts_or_appends
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Shop").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_starts_or_appends).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_starts_or_appends).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model, bool http = false)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions { RootNamespace = "Shop", ResolveType = resolve, WolverineHttp = http });

    private static string codeOf(ScaffoldPlan plan, string file)
        => ScaffoldCompilation.Unwrapped(plan.Files.Single(x => x.RelativePath == Path.Combine("Features", file)).Code
            .ReplaceLineEndings("\n"));

    [Fact]
    public void a_handler_takes_a_nullable_write_model_and_creates_the_stream_only_when_it_is_missing()
    {
        var result = plan(declared(m => m.Command<AddItem>().TriggeredBy(TriggerKind.MessageHandler)
            .StartsOrAppendsTo<Cart>().Emits<CartCreated>().Emits<ItemAdded>()));

        var code = codeOf(result, "AddItem.cs");
        code.ShouldContain("public static EventsToAppend Handle(AddItem command, [WriteModel] Cart? cart)");
        code.ShouldContain("var events = new EventsToAppend();");
        code.ShouldContain("if (cart is null) events += new CartCreated(...);");
        code.ShouldContain("events += new ItemAdded(...);");
        code.IndexOf("CartCreated(...)", StringComparison.Ordinal).ShouldBeLessThan(code.IndexOf("ItemAdded(...)", StringComparison.Ordinal));
        code.ShouldNotContain("StartStream");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void an_endpoint_answers_no_creation_response_and_its_guards_see_the_nullable_cart()
    {
        var code = codeOf(plan(declared(m => m.Command<AddItem>().TriggeredBy(TriggerKind.Http)
            .StartsOrAppendsTo<Cart>().Emits<CartCreated>().Emits<ItemAdded>()
            .Refuses("The cart already holds three items")), http: true), "AddItem.cs");

        code.ShouldContain("public static IEnumerable<string> Validate(AddItem command, Cart? cart)");
        code.ShouldContain("[WriteModel] Cart? cart");
        code.ShouldNotContain("CreationResponse");
        code.ShouldNotContain("StartStream");

        // GH-6649 (GH-6647): EventsToAppend first is no body, which Wolverine.HTTP answers 204 by itself
        code.ShouldNotContain("[EmptyResponse]");
    }

    [Fact]
    public void a_translation_that_appends_the_streams_creation_event_keeps_the_nullable_write_model()
    {
        // GH-6649: only the null check reads the Product, and that is what tells a new stream from an existing one
        var code = codeOf(plan(declared(m => m.Translation("InventoryReport").Command<ExternalInventoryChanged>()
            .TriggeredBy("The inventory system reports", TriggerKind.External)
            .StartsOrAppendsTo<Product>().Emits<ProductCreated>().Emits<InventoryChanged>())), "InventoryReport.cs");

        code.ShouldContain("[WriteModel] Product? product");
        code.ShouldContain("if (product is null) events += new ProductCreated(...);");
        code.ShouldNotContain("AppendEvents<");
    }

    [Fact]
    public void a_translation_recording_onto_its_product_starts_the_stream_with_the_first_report()
    {
        var result = plan(declared(m => m.Translation("InventoryReport").Command<ExternalInventoryChanged>()
            .TriggeredBy("The inventory system reports", TriggerKind.External)
            .ExternalSystem("Inventory system", ExternalSystemDirection.Inbound)
            .StartsOrAppendsTo<Product>().Emits<InventoryChanged>()));

        // GH-6649 (GH-6648): it appends no creation event, so nothing in it reads the Product: it appends with
        // Storage.AppendEvents<Product>, which starts the stream with the first report, rather than loading a [WriteModel]
        // Product? it never uses
        var code = codeOf(result, "InventoryReport.cs");
        code.ShouldContain("public static AppendEvents<Product> Handle(ExternalInventoryChanged command)");
        code.ShouldContain("return Storage.AppendEvents<Product>(command.ProductId, new InventoryChanged(...));");
        code.ShouldContain("// No optimistic concurrency check: use [WriteModel] Product or [WriteAggregate] if the decision needs one");
        code.ShouldNotContain("[WriteModel] Product?");
        code.ShouldNotContain("StartStream");
    }

    [Fact]
    public void a_plain_stream_start_still_starts_the_stream()
    {
        var code = codeOf(plan(declared(m => m.Command<AddItem>().TriggeredBy(TriggerKind.MessageHandler)
            .StartsStream<Cart>().Emits<CartCreated>().Emits<ItemAdded>())), "AddItem.cs");

        code.ShouldContain("public static StartStream Handle(AddItem command)");
        code.ShouldContain("Storage.StartStream<Cart>(id, new CartCreated(...), new ItemAdded(...))");
    }

    [Fact]
    public void describe_says_the_slice_starts_or_appends_to_the_stream()
    {
        var report = EventModelReport.Plain(declared(m =>
        {
            m.Command<AddItem>().TriggeredBy(TriggerKind.MessageHandler).StartsOrAppendsTo<Cart>().Emits<ItemAdded>();
            m.Command<OpenBox>().TriggeredBy(TriggerKind.MessageHandler).StartsStream<Box>().Emits<BoxOpened>();
        })).ReplaceLineEndings("\n");

        report.ShouldContain("starts or appends to: the Cart stream\n");
        report.ShouldContain("starts: the Box stream\n");
    }
}

public record AddItem(Guid CartId, Guid ItemId, Guid ProductId);
public record CartCreated(Guid CartId);
public record ItemAdded(Guid CartId, Guid ItemId, Guid ProductId);

public class Cart
{
    public Guid Id { get; set; }
}

public record ExternalInventoryChanged(Guid ProductId, int Inventory);
public record InventoryChanged(Guid ProductId, int Inventory);
public record ProductCreated(Guid ProductId);

public class Product
{
    public Guid Id { get; set; }
}

public record OpenBox(Guid SubscriberId);
public record BoxOpened(Guid SubscriberId);

public class Box
{
    public Guid Id { get; set; }
}
