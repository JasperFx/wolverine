using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModelForwarding;

// The Wolverine 7.2 release rehearsal (finding F15): an automation that reacts to an event this application appends runs
// only when the event store forwards appended events to Wolverine (UseFastEventForwarding). Its pending specification acts
// with the event itself, so it passed with the automation dead in the running application, and nothing said so.
public class event_model_scaffold_forward_trigger_event
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Shop").WithProvenance(EventModelProvenance.Declared);
    }

    private static ScaffoldPlan plan(EventModelDescriptor model, bool? forwards)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions
        {
            RootNamespace = "Shop", WolverineHttp = false, ForwardsEventsOnCommit = forwards
        });

    // The price-change chapter: the pricing system's report becomes PriceChanged, and an automation reacts to it
    private static EventModelDescriptor priceChange(bool external = false) => declared(m =>
    {
        m.Translation("PricingReport").Command<PricingReported>()
            .TriggeredBy("The pricing system reports", TriggerKind.External)
            .ExternalSystem("Pricing system", ExternalSystemDirection.Inbound)
            .Against<ProductLine>().Emits<PriceChanged>();

        var automation = m.Automation("ArchiveItem").On<PriceChanged>();
        if (external) automation.External("Pricing system");
        automation.Command<ArchiveItem>().Against<ShoppingCart>().Emits<ItemArchived>();
    });

    [Fact]
    public void an_automation_on_an_event_the_application_appends_needs_forwarding()
    {
        var notice = plan(priceChange(), forwards: false).Notices
            .Single(x => x.Code == ScaffoldNoticeCodes.ForwardTriggerEvent);

        notice.Kind.ShouldBe(ScaffoldNoticeKind.Edit);
        notice.Subject.ShouldBe("event forwarding");
        notice.Message.ShouldContain("PriceChanged (appended by 'PricingReport'; reacted to by 'ArchiveItem')");
        notice.Message.ShouldContain("m.UseFastEventForwarding = true");
        notice.Message.ShouldContain("PublishEventsToWolverine");
        notice.Message.ShouldContain("a specification that acts on the slice appending the event is the one that proves the wiring");
    }

    [Fact]
    public void nothing_to_say_when_the_store_forwards()
        => plan(priceChange(), forwards: true).Notices
            .ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ForwardTriggerEvent);

    [Fact]
    public void nothing_to_say_when_no_event_store_integration_is_known()
        => plan(priceChange(), forwards: null).Notices
            .ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ForwardTriggerEvent);

    [Fact]
    public void an_event_from_an_external_system_arrives_on_a_listener_and_needs_no_forwarding()
        => plan(priceChange(external: true), forwards: false).Notices
            .ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ForwardTriggerEvent);

    [Fact]
    public void an_event_no_slice_appends_is_not_this_applications_to_forward()
    {
        var model = declared(m => m.Automation("ArchiveItem").On<PriceChanged>()
            .Command<ArchiveItem>().Against<ShoppingCart>().Emits<ItemArchived>());

        plan(model, forwards: false).Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ForwardTriggerEvent);
    }

    [Fact]
    public void one_notice_for_every_automation_that_needs_it()
    {
        var model = declared(m =>
        {
            m.Command<SubmitCart>().TriggeredBy(TriggerKind.MessageHandler).Against<ShoppingCart>().Emits<CartSubmitted>();
            m.Translation("PricingReport").Command<PricingReported>()
                .TriggeredBy("The pricing system reports", TriggerKind.External)
                .Against<ProductLine>().Emits<PriceChanged>();
            m.Automation("ArchiveItem").On<PriceChanged>().Command<ArchiveItem>().Against<ShoppingCart>().Emits<ItemArchived>();
            m.Automation("PublishCart").On<CartSubmitted>().Command<PublishCart>().Against<ShoppingCart>().Emits<CartPublished>();
        });

        var notice = plan(model, forwards: false).Notices.Single(x => x.Code == ScaffoldNoticeCodes.ForwardTriggerEvent);

        notice.Message.ShouldContain("PriceChanged (appended by 'PricingReport'; reacted to by 'ArchiveItem')");
        notice.Message.ShouldContain("CartSubmitted (appended by 'SubmitCart'; reacted to by 'PublishCart')");
        notice.Message.ShouldContain("acts with each event itself");
    }

    [Fact]
    public void the_notice_is_in_the_json_plan_with_its_code()
        => SliceScaffolder.ToJson(plan(priceChange(), forwards: false), "Shop", "/app", true)
            .ShouldContain("forward-trigger-event");
}

public record PricingReported(Guid ProductLineId, decimal Price);
public record PriceChanged(Guid ProductLineId, decimal Price);
public record ArchiveItem(Guid ShoppingCartId, Guid ProductLineId);
public record ItemArchived(Guid ShoppingCartId, Guid ItemId);
public record SubmitCart(Guid ShoppingCartId);
public record CartSubmitted(Guid ShoppingCartId);
public record PublishCart(Guid ShoppingCartId);
public record CartPublished(Guid ShoppingCartId);

public class ProductLine
{
    public Guid Id { get; set; }
}

public class ShoppingCart
{
    public Guid Id { get; set; }
}
