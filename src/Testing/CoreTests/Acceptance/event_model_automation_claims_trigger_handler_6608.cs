using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace CoreTests.Acceptance.EventModel6608;

// GH-6608 (from CritterStackSamples#61): an automation that hears its trigger event has a handler for that event
// (PriceChangedHandler, PublishCartHandler.Handle(CartSubmitted)). Derived slices are named for their message, so
// the model showed a stray 'PriceChanged' slice next to the declared 'ArchiveItem' automation: the GH-4831 trigger
// join matched them, but the rename was dropped because the command handler already made an 'ArchiveItem' slice.
// A declared Automation(...).On<T>().Command<C>() now claims the derived slice whose handler takes T and publishes C,
// and records its handler as an entry point of the automation's slice.
public class event_model_automation_claims_trigger_handler_6608
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("board").WithProvenance(EventModelProvenance.Declared);
    }

    private static EventModelDescriptor derived(params EventModelSliceDescriptor[] slices)
        => new EventModelDescriptor("app", slices).WithProvenance(EventModelProvenance.Derived);

    private static EventModelSliceDescriptor handled<TMessage>(Type handler, params Type[] published)
        => EventModelSliceDescriptor.Named(typeof(TMessage).Name) with
        {
            CommandType = TypeDescriptor.For(typeof(TMessage)),
            HandlerType = TypeDescriptor.For(handler),
            HandlerMethod = "Handle",
            TriggerKind = TriggerKind.MessageHandler,
            Pattern = SlicePattern.Command,
            PublishedMessages = published.Select(TypeDescriptor.For).ToList()
        };

    private static EventModelDescriptor merged(params EventModelDescriptor[] descriptors)
        => EventModelDescriptor.Merge("app", EventModelSliceAlignment.AlignSliceNames(descriptors));

    private static EventModelDescriptor archiveItemModel()
        => declared(m => m.Automation(nameof(ArchiveItem)).On<PriceChanged>().Command<ArchiveItem>().Emits<ItemArchived>());

    [Fact]
    public void the_automation_claims_the_handler_of_its_trigger_that_publishes_its_command()
    {
        var model = merged(
            archiveItemModel(),
            derived(
                handled<PriceChanged>(typeof(PriceChangedHandler), typeof(ArchiveItem)),
                handled<ArchiveItem>(typeof(ArchiveItemHandler))));

        var slice = model.Slices.ShouldHaveSingleItem();
        slice.Name.ShouldBe(nameof(ArchiveItem));
        slice.HandlerType!.Name.ShouldBe(nameof(ArchiveItemHandler));

        var entryPoint = slice.AdditionalEntryPoints.ShouldHaveSingleItem();
        entryPoint.Kind.ShouldBe(TriggerKind.MessageHandler);
        entryPoint.HandlerType!.Name.ShouldBe(nameof(PriceChangedHandler));
        entryPoint.HandlerMethod.ShouldBe("Handle");
    }

    [Fact]
    public void a_trigger_handler_whose_publications_cannot_be_read_is_claimed_too()
    {
        // The sample's PriceChangedHandler returns OutgoingMessages, so the code cannot say what it publishes
        var model = merged(
            archiveItemModel(),
            derived(
                handled<PriceChanged>(typeof(PriceChangedHandler)),
                handled<ArchiveItem>(typeof(ArchiveItemHandler))));

        model.Slices.Select(x => x.Name).ShouldBe(new[] { nameof(ArchiveItem) });
        model.Slices.Single().AdditionalEntryPoints.ShouldHaveSingleItem().HandlerType!.Name
            .ShouldBe(nameof(PriceChangedHandler));
    }

    [Fact]
    public void a_trigger_handler_publishing_something_else_is_not_claimed()
    {
        var model = merged(
            archiveItemModel(),
            derived(
                handled<PriceChanged>(typeof(PriceChangedHandler), typeof(NotifyShopper)),
                handled<ArchiveItem>(typeof(ArchiveItemHandler))));

        model.Slices.Select(x => x.Name).ShouldBe(new[] { nameof(ArchiveItem), nameof(PriceChanged) }, ignoreOrder: true);
        model.Slices.Single(x => x.Name == nameof(ArchiveItem)).AdditionalEntryPoints.ShouldBeEmpty();
    }

    [Fact]
    public void both_chains_on_one_handler_class_still_fold()
    {
        // PublishCart: Handle(CartSubmitted) and Handle(PublishCart) on one class, so the handler type joins nothing
        var model = merged(
            declared(m => m.Automation(nameof(PublishCart)).On<CartSubmitted>().Command<PublishCart>().Emits<CartPublished>()),
            derived(
                handled<CartSubmitted>(typeof(PublishCartHandler), typeof(PublishCart)),
                handled<PublishCart>(typeof(PublishCartHandler))));

        var slice = model.Slices.ShouldHaveSingleItem();
        slice.Name.ShouldBe(nameof(PublishCart));
        slice.CommandType!.Name.ShouldBe(nameof(PublishCart));

        var entryPoint = slice.AdditionalEntryPoints.ShouldHaveSingleItem();
        entryPoint.HandlerType!.Name.ShouldBe(nameof(PublishCartHandler));
        entryPoint.HandlerMethod.ShouldBe("Handle");
    }

    [Fact]
    public void slices_stay_separate_when_the_trigger_handler_publishes_the_commands_of_several_automations()
    {
        var descriptors = new[]
        {
            declared(m =>
            {
                m.Automation(nameof(ArchiveItem)).On<PriceChanged>().Command<ArchiveItem>();
                m.Automation(nameof(NotifyShopper)).On<ShopperOptedIn>().Command<NotifyShopper>();
            }),
            derived(
                handled<PriceChanged>(typeof(PriceChangedHandler), typeof(ArchiveItem), typeof(NotifyShopper)),
                handled<ArchiveItem>(typeof(ArchiveItemHandler)),
                handled<NotifyShopper>(typeof(NotifyShopperHandler)))
        };

        var model = merged(descriptors);

        model.Slices.Select(x => x.Name)
            .ShouldBe(new[] { nameof(ArchiveItem), nameof(NotifyShopper), nameof(PriceChanged) }, ignoreOrder: true);
        model.Slices.ShouldAllBe(x => x.AdditionalEntryPoints.Count == 0);
    }

    [Fact]
    public void slices_stay_separate_when_two_automations_hear_the_same_trigger()
    {
        var model = merged(
            declared(m =>
            {
                m.Automation(nameof(ArchiveItem)).On<PriceChanged>().Command<ArchiveItem>();
                m.Automation(nameof(NotifyShopper)).On<PriceChanged>().Command<NotifyShopper>();
            }),
            derived(
                handled<PriceChanged>(typeof(PriceChangedHandler), typeof(ArchiveItem)),
                handled<ArchiveItem>(typeof(ArchiveItemHandler)),
                handled<NotifyShopper>(typeof(NotifyShopperHandler))));

        model.Slices.Select(x => x.Name)
            .ShouldBe(new[] { nameof(ArchiveItem), nameof(NotifyShopper), nameof(PriceChanged) }, ignoreOrder: true);
        model.Slices.ShouldAllBe(x => x.AdditionalEntryPoints.Count == 0);
    }

    [Fact]
    public void an_automation_with_no_command_handler_keeps_the_gh_4831_rename()
    {
        // Nothing else is named for the automation, so the trigger handler simply takes the declared name
        var model = merged(archiveItemModel(), derived(handled<PriceChanged>(typeof(PriceChangedHandler), typeof(ArchiveItem))));

        var slice = model.Slices.ShouldHaveSingleItem();
        slice.Name.ShouldBe(nameof(ArchiveItem));
        slice.HandlerType!.Name.ShouldBe(nameof(PriceChangedHandler));
        slice.AdditionalEntryPoints.ShouldBeEmpty();
    }

    private static async Task<EventModelDescriptor> assemble(Action<EventModelBuilder> model, params Type[] handlers)
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ShoppingCart";
                var discovery = opts.Discovery.DisableConventionalDiscovery();
                foreach (var handler in handlers) discovery.IncludeType(handler);
                opts.Services.AddEventModel("ShoppingCart", model);
            })
            .StartAsync(TestContext.Current.CancellationToken);

        return (await WolverineEventModelExport.AssembleSetAsync(host.Services, token: TestContext.Current.CancellationToken))
            .Models.Single();
    }

    private static void priceChange(EventModelBuilder m)
        => m.Automation(nameof(ArchiveItem))
            .TriggeredBy("A product's price changed", TriggerKind.MessageHandler)
            .On<PriceChanged>()
            .Command<ArchiveItem>()
            .Emits<ItemArchived>();

    private static void submission(EventModelBuilder m)
        => m.Automation(nameof(PublishCart))
            .TriggeredBy("A cart was submitted", TriggerKind.MessageHandler)
            .On<CartSubmitted>()
            .Command<PublishCart>()
            .Emits<CartPublished>();

    private static IEnumerable<string> hotspotsOf(EventModelDescriptor model)
        => model.Hotspots.Concat(model.Slices.SelectMany(x => x.Hotspots)).Select(x => $"{x.Origin}: {x.Text}").Order();

    [Fact]
    public async Task the_export_folds_a_trigger_handler_on_its_own_class_into_the_automation()
    {
        var model = await assemble(priceChange, typeof(PriceChangedHandler), typeof(ArchiveItemHandler));

        model.Slices.Select(x => x.Name).ShouldNotContain(nameof(PriceChanged));
        var slice = model.Slices.Single(x => x.Name == nameof(ArchiveItem));
        slice.HandlerType!.Name.ShouldBe(nameof(ArchiveItemHandler));
        var entryPoint = slice.AdditionalEntryPoints.ShouldHaveSingleItem();
        entryPoint.Kind.ShouldBe(TriggerKind.MessageHandler);
        entryPoint.HandlerType!.Name.ShouldBe(nameof(PriceChangedHandler));
        entryPoint.HandlerMethod.ShouldBe(nameof(PriceChangedHandler.Handle));

        // no new hotspots: the model reads as it would had the trigger handler never been written
        var withoutTriggerHandler = await assemble(priceChange, typeof(ArchiveItemHandler));
        hotspotsOf(model).ShouldBe(hotspotsOf(withoutTriggerHandler));
    }

    [Fact]
    public async Task the_export_folds_a_trigger_handler_whose_publications_it_cannot_read()
    {
        var model = await assemble(priceChange, typeof(OutgoingPriceChangedHandler), typeof(ArchiveItemHandler));

        model.Slices.Select(x => x.Name).ShouldNotContain(nameof(PriceChanged));
        model.Slices.Single(x => x.Name == nameof(ArchiveItem)).AdditionalEntryPoints.ShouldHaveSingleItem()
            .HandlerType!.Name.ShouldBe(nameof(OutgoingPriceChangedHandler));
    }

    [Fact]
    public async Task the_export_folds_a_trigger_handler_sharing_a_class_with_the_command_handler()
    {
        var model = await assemble(submission, typeof(PublishCartHandler));

        model.Slices.Select(x => x.Name).ShouldNotContain(nameof(CartSubmitted));
        var slice = model.Slices.Single(x => x.Name == nameof(PublishCart));
        slice.HandlerType!.Name.ShouldBe(nameof(PublishCartHandler));
        slice.AdditionalEntryPoints.ShouldHaveSingleItem().HandlerType!.Name.ShouldBe(nameof(PublishCartHandler));

        var withoutTriggerHandler = await assemble(submission, typeof(PublishCartOnlyHandler));
        hotspotsOf(model).ShouldBe(hotspotsOf(withoutTriggerHandler));
    }

    [Fact]
    public async Task the_export_leaves_both_slices_when_two_automations_hear_the_trigger()
    {
        var model = await assemble(m =>
            {
                priceChange(m);
                m.Automation(nameof(NotifyShopper)).On<PriceChanged>().Command<NotifyShopper>();
            },
            typeof(PriceChangedHandler), typeof(ArchiveItemHandler), typeof(NotifyShopperHandler));

        model.Slices.Select(x => x.Name).ShouldContain(nameof(PriceChanged));
        model.Slices.ShouldAllBe(x => x.AdditionalEntryPoints.Count == 0);
    }

    [Fact]
    public async Task a_specification_that_receives_the_trigger_still_links_to_the_automation()
    {
        // A spec that acts with WhenReceived(new PriceChanged(...)) binds by that message type. It used to link to the
        // stray 'PriceChanged' slice; with that slice folded away it links to the automation that hears it.
        var model = await assemble(priceChange, typeof(PriceChangedHandler), typeof(ArchiveItemHandler));
        var set = new EventModelSetDescriptor("ShoppingCart", new[] { model });

        var linked = WolverineEventModelExport.LinkSpecifications(set, new[]
        {
            new SpecificationBindingDescriptor("PriceChange/archives_the_item") { CommandType = TypeDescriptor.For(typeof(PriceChanged)) },
            new SpecificationBindingDescriptor("PriceChange/archive_item") { CommandType = TypeDescriptor.For(typeof(ArchiveItem)) },
            new SpecificationBindingDescriptor("PriceChange/by_name") { SliceName = nameof(ArchiveItem) }
        }).Models.Single();

        linked.Slices.Single(x => x.Name == nameof(ArchiveItem)).Specifications.Select(x => x.Identity)
            .ShouldBe(new[] { "PriceChange/archives_the_item", "PriceChange/archive_item", "PriceChange/by_name" },
                ignoreOrder: true);
        linked.Hotspots.ShouldNotContain(x => x.Origin == HotspotOrigin.UnresolvedSpecification);
    }
}

public record PriceChanged(Guid ProductId);

public record ArchiveItem(Guid CartId, Guid ProductId);

public record ItemArchived(Guid CartId);

public record NotifyShopper(Guid ProductId);

public record ShopperOptedIn(Guid ShopperId);

public static class PriceChangedHandler
{
    public static ArchiveItem Handle(PriceChanged changed) => new(Guid.NewGuid(), changed.ProductId);
}

// The sample's shape: one command per cart, so the publications are not in the signature
public static class OutgoingPriceChangedHandler
{
    public static OutgoingMessages Handle(PriceChanged changed)
        => new() { new ArchiveItem(Guid.NewGuid(), changed.ProductId) };
}

public static class ArchiveItemHandler
{
    public static ItemArchived Handle(ArchiveItem command) => new(command.CartId);
}

public static class NotifyShopperHandler
{
    public static void Handle(NotifyShopper command)
    {
    }
}

public record CartSubmitted(Guid CartId);

public record PublishCart(Guid CartId);

public record CartPublished(Guid CartId);

public static class PublishCartHandler
{
    public static PublishCart Handle(CartSubmitted submitted) => new(submitted.CartId);

    public static CartPublished Handle(PublishCart command) => new(command.CartId);
}

public static class PublishCartOnlyHandler
{
    public static CartPublished Handle(PublishCart command) => new(command.CartId);
}
