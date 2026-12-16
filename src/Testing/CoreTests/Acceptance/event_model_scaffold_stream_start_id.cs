using CoreTests.Acceptance.EventModel4832;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModelStreamStartId;

// The Wolverine 7.2 release rehearsal (finding F9): a slice declared .StartsStream<T>() minted var id =
// Guid.CreateVersion7() although its command carried the stream's id -- AddItem(CartId, ...) and the translation
// ExternalInventoryChanged(ProductId, ...). For the translation that was a new random Product stream per report, so the
// product's views could never be read by its id. A command that carries the id, by the rule the aggregate handler workflow
// reads it with ([Identity], {Aggregate}Id, Id), now starts the stream under it; the handler mints one only otherwise.
public class event_model_scaffold_stream_start_id
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Shop").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_stream_start_id).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_stream_start_id).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model, bool http = false)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions { RootNamespace = "Shop", ResolveType = resolve, WolverineHttp = http });

    private static string codeOf(ScaffoldPlan plan, string file)
        => ScaffoldCompilation.Unwrapped(plan.Files.Single(x => x.RelativePath == Path.Combine("Features", file)).Code
            .ReplaceLineEndings("\n"));

    [Fact]
    public void a_command_carrying_the_aggregates_id_starts_the_stream_under_it()
    {
        var result = plan(declared(m => m.Command<AddItem>().TriggeredBy(TriggerKind.MessageHandler)
            .StartsStream<Cart>().Emits<CartCreated>().Emits<ItemAdded>()));

        var code = codeOf(result, "AddItem.cs");
        code.ShouldContain("var id = command.CartId; return Storage.StartStream<Cart>(id, new CartCreated(...), new ItemAdded(...));");
        code.ShouldNotContain("Guid.CreateVersion7()");

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    [Fact]
    public void an_endpoint_answers_with_the_id_its_command_carried()
    {
        var code = codeOf(plan(declared(m => m.Command<AddItem>().TriggeredBy(TriggerKind.Http)
            .StartsStream<Cart>().Emits<CartCreated>().Emits<ItemAdded>()), http: true), "AddItem.cs");

        code.ShouldContain("var id = command.CartId; return (new CreationResponse<Guid>($\"/api/cart/{id}\", id), Storage.StartStream<Cart>(id, ");
        code.ShouldNotContain("Guid.CreateVersion7()");
    }

    [Fact]
    public void a_translation_records_onto_the_stream_its_message_names()
    {
        var result = plan(declared(m => m.Translation("InventoryReport").Command<ExternalInventoryChanged>()
            .TriggeredBy("The inventory system reports", TriggerKind.External)
            .ExternalSystem("Inventory system", ExternalSystemDirection.Inbound)
            .StartsStream<Product>().Emits<InventoryChanged>()));

        // A translation's handler and file are named for its slice
        var code = codeOf(result, "InventoryReport.cs");

        code.ShouldContain("var id = command.ProductId; return Storage.StartStream<Product>(id, new InventoryChanged(...));");
    }

    [Fact]
    public void a_lone_id_member_is_the_streams_id()
    {
        var code = codeOf(plan(declared(m => m.Command<RegisterMember>().TriggeredBy(TriggerKind.MessageHandler)
            .StartsStream<Membership>().Emits<MemberRegistered>())), "RegisterMember.cs");

        code.ShouldContain("var id = command.Id; return Storage.StartStream<Membership>(id, new MemberRegistered(...));");
    }

    [Fact]
    public void a_command_carrying_no_id_still_gets_a_minted_one()
    {
        var code = codeOf(plan(declared(m => m.Command<OpenBox>().TriggeredBy(TriggerKind.MessageHandler)
            .StartsStream<Box>().Emits<BoxOpened>())), "OpenBox.cs");

        // GH-4888: sequential, never Guid.NewGuid()
        code.ShouldContain("var id = Guid.CreateVersion7(); return Storage.StartStream<Box>(id, new BoxOpened(...));");
    }
}

public record AddItem(Guid CartId, string Description, decimal Price, Guid ItemId, Guid ProductId);
public record CartCreated(Guid CartId);
public record ItemAdded(Guid CartId, Guid ItemId, Guid ProductId, decimal Price);

public class Cart
{
    public Guid Id { get; set; }
}

public record ExternalInventoryChanged(Guid ProductId, int Inventory);
public record InventoryChanged(Guid ProductId, int Inventory);

public class Product
{
    public Guid Id { get; set; }
}

public record RegisterMember(Guid Id, string Name);
public record MemberRegistered(Guid Id, string Name);

public class Membership
{
    public Guid Id { get; set; }
}

// Carries the subscriber, not the box: the box's id is the handler's to mint
public record OpenBox(Guid SubscriberId);
public record BoxOpened(Guid SubscriberId);

public class Box
{
    public Guid Id { get; set; }
}
