using CoreTests.Acceptance.EventModel4832;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6602;

// GH-6602 (found in the ShoppingCart sample, CritterStackSamples#61): an automation that reacts to an event and issues a
// command of its own against an aggregate was scaffolded as ONE handler taking the event and [WriteModel] Cart. The
// event carries no cart id, so Wolverine refused the handler when it compiled it and the host stopped. Now the trigger
// handler issues the command, and the command's handler decides against the aggregate, as a command slice's would.
public class event_model_scaffold_automation_command_6602
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Shop").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_automation_command_6602).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_automation_command_6602).Namespace &&
                                 x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model, Action<SliceScaffoldOptions>? configure = null)
    {
        var options = new SliceScaffoldOptions
        {
            RootNamespace = "Shop",
            ResolveType = resolve,
            // The handlers: this project does not reference Wolverine.Http
            WolverineHttp = false
        };
        configure?.Invoke(options);
        return SliceScaffolder.Plan(model, options);
    }

    private static void archiveItem(EventModelBuilder m)
        => m.Automation("ArchiveItem").On<PriceChanged>().Reads<CartsWithProducts>()
            .Command<ArchiveItem>().Against<Cart>().Emits<ItemArchived>();

    private static string fileOf(ScaffoldPlan plan, string name)
        => plan.Files.Single(x => x.RelativePath == Path.Combine("Features", name + ".cs")).Code.ReplaceLineEndings("\n");

    [Fact]
    public void the_events_handler_is_named_for_the_event_and_issues_one_command_per_item_on_the_to_do_list()
    {
        var result = plan(declared(archiveItem));
        var code = fileOf(result, "ArchiveItem");

        code.ShouldContain("public static class PriceChangedHandler");
        code.ShouldContain("public static IEnumerable<ArchiveItem> Handle(PriceChanged priceChanged)");
        code.ShouldContain("using System.Collections.Generic;");
        ScaffoldCompilation.Unwrapped(code)
            .ShouldContain("\"TODO: ArchiveItem -- return one ArchiveItem per item on the automation's to-do list: toDo.Select(item => new ArchiveItem(...))\");");
        code.ShouldNotContain("OutgoingMessages");
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.TriggerHandlerNamedForAutomation);

        // The todo list is a query: nothing on the event identifies it
        code.ShouldContain("// TODO: read the CartsWithProducts: query it in a Load method on this class, or give PriceChanged a CartsWithProductsId for [Entity]");

        // Never [WriteModel] on the event, which carries no cart id
        code.ShouldNotContain("PriceChanged priceChanged, [WriteModel]");
        code.ShouldNotContain("Handle(PriceChanged priceChanged, [WriteModel] Cart cart)");
    }

    [Fact]
    public void the_commands_handler_decides_against_the_aggregate()
    {
        var code = fileOf(plan(declared(archiveItem)), "ArchiveItem");

        code.ShouldContain("public static class ArchiveItemHandler");
        code.ShouldContain("public static ItemArchived Handle(ArchiveItem command, [WriteModel] Cart cart)");

        // Two handler classes, one Handle each
        code.Split("public static class ").Length.ShouldBe(3);
        code.Split("public static ").Count(x => x.Contains(" Handle(")).ShouldBe(2);
    }

    [Fact]
    public void the_commands_handler_carries_the_refusal_guards()
    {
        var code = fileOf(plan(declared(m => m.Automation("ArchiveItem").On<PriceChanged>()
            .Command<ArchiveItem>().Against<Cart>().Emits<ItemArchived>().Refuses("Item is already archived"))), "ArchiveItem");

        var trigger = code[..code.IndexOf("public static class ArchiveItemHandler", StringComparison.Ordinal)];
        var command = code[code.IndexOf("public static class ArchiveItemHandler", StringComparison.Ordinal)..];

        trigger.ShouldNotContain("Item is already archived");

        // GH-6684: only the automation issues ArchiveItem, so a guard that holds records nothing rather than throwing
        command.ShouldContain("public static ItemArchived? Handle(ArchiveItem command, [WriteModel] Cart cart)");
        command.ShouldContain("if (itemIsAlreadyArchived) return null;");
        command.ShouldNotContain("InvalidOperationException");
    }

    [Fact]
    public void the_scaffolded_handlers_compile()
    {
        var result = plan(declared(archiveItem));
        ScaffoldCompilation.Errors(result.Files.Where(x => x.InsertInto is null && x.AppendClass is null)).ShouldBeEmpty();
    }

    [Fact]
    public void the_commands_handler_goes_into_the_file_that_declares_the_command()
    {
        var result = plan(declared(archiveItem),
            o => o.FindSourceFile = type => type == typeof(ArchiveItem) ? "Features/Carts/ArchiveItem.cs" : null);

        var appended = result.Files.Single(x => x.AppendClass is not null);
        appended.RelativePath.ShouldBe("Features/Carts/ArchiveItem.cs");
        appended.AppendClass.ShouldBe("ArchiveItemHandler");
        appended.Code.ShouldContain("public static ItemArchived Handle(ArchiveItem command, [WriteModel] Cart cart)");

        // GH-6611: beside the command, the slice's own name being the command's file
        var trigger = result.Files.Single(x => x.RelativePath == Path.Combine("Features", "Carts", "PriceChangedHandler.cs")).Code;
        trigger.ShouldContain("public static class PriceChangedHandler");
        trigger.ShouldContain($"namespace {typeof(ArchiveItem).Namespace};");
        trigger.ShouldNotContain("public static class ArchiveItemHandler");
    }

    [Fact]
    public void a_command_another_slice_declares_gets_its_handler_from_that_slice_only()
    {
        var result = plan(declared(m =>
        {
            m.Automation("Archive On Price Change").On<PriceChanged>().Command<ArchiveItem>().Against<Cart>().Emits<ItemArchived>();
            m.Command<ArchiveItem>().TriggeredBy(TriggerKind.MessageHandler).Against<Cart>().Emits<ItemArchived>();
        }));

        var automation = fileOf(result, "ArchiveOnPriceChange");
        automation.ShouldContain("public static IEnumerable<ArchiveItem> Handle(PriceChanged priceChanged)");
        automation.ShouldNotContain("[WriteModel] Cart cart");

        // One handler for the command in the whole plan: the command slice's
        result.Files.Count(x => x.Code.Contains("Handle(ArchiveItem command")).ShouldBe(1);
        fileOf(result, "ArchiveItem").ShouldContain("public static ItemArchived Handle(ArchiveItem command, [WriteModel] Cart cart)");
    }

    [Fact]
    public void a_command_declared_by_name_carries_the_aggregates_id_not_the_event()
    {
        var result = plan(declared(m => m.Automation("ArchiveCartLine").On("ProductRepriced")
            .Command("ArchiveCartLineRequest").Against<Cart>().Emits("CartLineArchived")));

        var code = fileOf(result, "ArchiveCartLine");

        // The command identifies the cart; the event it reacts to does not have to
        code.ShouldContain("public record ArchiveCartLineRequest(Guid Id);");
        code.ShouldContain("public record ProductRepriced;");
        code.ShouldContain("public static class ProductRepricedHandler");
        code.ShouldContain("public static IEnumerable<ArchiveCartLineRequest> Handle(ProductRepriced productRepriced)");
        code.ShouldContain("public static CartLineArchived Handle(ArchiveCartLineRequest command, [WriteModel] Cart cart)");

        ScaffoldCompilation.Errors(result.Files.Where(x => x.InsertInto is null && x.AppendClass is null)).ShouldBeEmpty();
    }

    [Fact]
    public void two_automations_reacting_to_the_same_event_are_each_named_for_the_automation()
    {
        var result = plan(declared(m =>
        {
            archiveItem(m);
            m.Automation("Reprice Wishlists").On<PriceChanged>().Command<RepriceWishlist>().Against<Wishlist>()
                .Emits<WishlistRepriced>();
        }));

        fileOf(result, "ArchiveItem").ShouldContain("public static class ArchiveItemAutomationHandler");
        fileOf(result, "RepriceWishlists").ShouldContain("public static class RepriceWishlistsAutomationHandler");
        result.Files.ShouldNotContain(x => x.Code.Contains("class PriceChangedHandler"));

        result.Notices.Where(x => x.Code == ScaffoldNoticeCodes.TriggerHandlerNamedForAutomation)
            .Select(x => x.Subject).OrderBy(x => x).ShouldBe(["ArchiveItem", "Reprice Wishlists"]);

        ScaffoldCompilation.Errors(result.Files.Where(x => x.InsertInto is null && x.AppendClass is null)).ShouldBeEmpty();
    }

    [Fact]
    public void a_type_the_application_already_has_by_the_events_handler_name_leaves_it_named_for_the_automation()
    {
        var result = plan(declared(m => m.Automation("Archive Discontinued").On<ProductDiscontinued>()
            .Command<ArchiveItem>().Against<Cart>().Emits<ItemArchived>()));

        var code = fileOf(result, "ArchiveDiscontinued");
        code.ShouldContain("public static class ArchiveDiscontinuedAutomationHandler");
        code.ShouldContain("public static IEnumerable<ArchiveItem> Handle(ProductDiscontinued productDiscontinued)");

        result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.TriggerHandlerNamedForAutomation).Message
            .ShouldContain($"already has a type named ProductDiscontinuedHandler ({typeof(ProductDiscontinuedHandler).FullName})");
    }

    [Fact]
    public void an_automation_whose_event_carries_no_stream_id_gets_a_todo_rather_than_a_write_model()
    {
        // No command of its own, and nothing on the event identifies the cart: never [WriteModel] on it
        var result = plan(declared(m => m.Automation("ArchiveOnPriceChange").On<PriceChanged>()
            .Against<Cart>().Emits<ItemArchived>()));

        var code = fileOf(result, "ArchiveOnPriceChange");
        code.ShouldNotContain("[WriteModel] Cart cart");
        code.ShouldContain("public static void Handle(PriceChanged priceChanged)");
        code.ShouldContain("// TODO: nothing on PriceChanged identifies the Cart stream");

        result.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.TriggerWithoutStreamId && x.Subject == "ArchiveOnPriceChange");
        ScaffoldCompilation.Errors(result.Files.Where(x => x.InsertInto is null && x.AppendClass is null)).ShouldBeEmpty();
    }

    [Fact]
    public void an_automation_whose_event_carries_the_stream_id_keeps_its_write_model()
    {
        var code = fileOf(plan(declared(m => m.Automation("ArchiveOnCartPriceChange").On<CartPriceChanged>()
            .Against<Cart>().Emits<ItemArchived>())), "ArchiveOnCartPriceChange");

        code.ShouldContain("public static ItemArchived Handle(CartPriceChanged cartPriceChanged, [WriteModel] Cart cart)");
    }

    [Fact]
    public void an_automation_whose_event_identifies_the_one_aggregate_issues_one_nullable_command()
    {
        // GH-6649: CartPriceChanged carries the cart's id and the automation reads no to-do list, so there is at most one
        // ArchiveItem to issue -- ArchiveItem?, not a fan-out -- and the handler is still named for the event (GH-6602)
        var result = plan(declared(m => m.Automation("ArchiveRepricedItem").On<CartPriceChanged>().Command<ArchiveItem>()
            .Against<Cart>().Emits<ItemArchived>()));

        var code = fileOf(result, "ArchiveRepricedItem");
        code.ShouldContain("public static class CartPriceChangedHandler");
        code.ShouldContain("public static ArchiveItem? Handle(CartPriceChanged cartPriceChanged)");
        ScaffoldCompilation.Unwrapped(code).ShouldContain("TODO: ArchiveRepricedItem -- return new ArchiveItem(...); or null to issue nothing");
        code.ShouldNotContain("IEnumerable<ArchiveItem>");

        ScaffoldCompilation.Errors(result.Files.Where(x => x.InsertInto is null && x.AppendClass is null)).ShouldBeEmpty();
    }

    [Fact]
    public void an_automation_reading_a_to_do_list_fans_out_even_when_its_event_identifies_an_aggregate()
    {
        // GH-6649: a read with no key is a to-do list to query, so the automation still issues one command per item
        var code = fileOf(plan(declared(m => m.Automation("ArchiveRepricedItem").On<CartPriceChanged>().Reads<CartsWithProducts>()
            .Command<ArchiveItem>().Against<Cart>().Emits<ItemArchived>())), "ArchiveRepricedItem");

        code.ShouldContain("public static IEnumerable<ArchiveItem> Handle(CartPriceChanged cartPriceChanged");
    }
}

// The ShoppingCart sample's shape: a price change fans out to every cart holding the product, so it carries no cart id
public record PriceChanged(Guid ProductId, decimal Price);

public record CartPriceChanged(Guid CartId, Guid ProductId);

public record ProductDiscontinued(Guid ProductId);

// What the application already calls its handler of ProductDiscontinued; ignored by the hosts in this test project
[Wolverine.Attributes.WolverineIgnore]
public static class ProductDiscontinuedHandler;

public record RepriceWishlist(Guid WishlistId);

public record WishlistRepriced;

public class Wishlist
{
    public Guid Id { get; set; }

    public void Apply(WishlistRepriced e)
    {
    }
}

public record ArchiveItem(Guid CartId, Guid ProductId);

public record ItemArchived(Guid ProductId);

public class CartsWithProducts
{
    public Guid Id { get; set; }
}

public class Cart
{
    public Guid Id { get; set; }

    public void Apply(ItemArchived e)
    {
    }
}
