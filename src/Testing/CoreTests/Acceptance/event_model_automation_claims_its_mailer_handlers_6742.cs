using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Xunit;

namespace CoreTests.Acceptance.EventModel6742;

using static MailerStandIns;

// GH-6742 (HotelManagement take 2). Automation("FolioMailer").On<FolioSettled>().Command<RecordFolioSent>().Publishes<MailFolio>()
// is coded as FolioSettled -> MailFolio (FolioMailerHandler) and MailFolio -> RecordFolioSent or a delayed MailFolio
// (MailFolioHandler, returning OutgoingMessages). GH-6711 joined the handler of RecordFolioSent, and the GH-6608 claim only
// took a trigger handler that published the command itself, so both mailer handlers were left as "(no chapter)" slices.
public class event_model_automation_claims_its_mailer_handlers_6742
{
    private const string ModelName = "Hotel6742";

    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build(ModelName).WithProvenance(EventModelProvenance.Declared);
    }

    private static EventModelDescriptor derived(params EventModelSliceDescriptor[] slices)
        => new EventModelDescriptor(ModelName, slices).WithProvenance(EventModelProvenance.Derived);

    private static EventModelSliceDescriptor handled<TMessage>(Type handler, Type[]? published = null, Type[]? emitted = null)
        => EventModelSliceDescriptor.Named(typeof(TMessage).Name) with
        {
            CommandType = TypeDescriptor.For(typeof(TMessage)),
            HandlerType = TypeDescriptor.For(handler),
            HandlerMethod = "Handle",
            TriggerKind = TriggerKind.MessageHandler,
            Pattern = SlicePattern.Command,
            PublishedMessages = (published ?? []).Select(TypeDescriptor.For).ToList(),
            EmittedEvents = (emitted ?? []).Select(TypeDescriptor.For).ToList()
        };

    private static EventModelDescriptor merged(params EventModelDescriptor[] descriptors)
        => EventModelDescriptor.Merge(ModelName,
            EventModelSliceAlignment.AlignDeclaredPatterns(EventModelSliceAlignment.AlignSliceNames(descriptors), _ => false));

    private static void folioMailer(EventModelBuilder m)
    {
        m.InDomain("Hotel").InChapter("Folios");
        m.Automation("FolioMailer")
            .On<FolioSettled>()
            .Command<RecordFolioSent>()
            .Against<Folio>()
            .Emits<FolioSent>()
            .Publishes<MailFolio>();
    }

    [Fact]
    public void the_trigger_handler_that_publishes_the_automations_own_message_and_the_handler_of_that_message_are_claimed()
    {
        var model = merged(
            declared(folioMailer),
            derived(
                handled<FolioSettled>(typeof(FolioMailerHandler), [typeof(MailFolio)]),
                // OutgoingMessages: nothing the code can read
                handled<MailFolio>(typeof(MailFolioHandler)),
                handled<RecordFolioSent>(typeof(RecordFolioSentHandler), emitted: [typeof(FolioSent)])));

        var slice = model.Slices.ShouldHaveSingleItem();
        slice.Name.ShouldBe("FolioMailer");
        slice.Chapter.ShouldBe("Folios");
        slice.HandlerType!.Name.ShouldBe(nameof(RecordFolioSentHandler));
        slice.AdditionalEntryPoints.Select(x => x.HandlerType!.Name)
            .ShouldBe([nameof(FolioMailerHandler), nameof(MailFolioHandler)], ignoreOrder: true);
    }

    [Fact]
    public void a_hop_handler_that_issues_the_command_is_claimed()
    {
        var model = merged(
            declared(folioMailer),
            derived(
                handled<FolioSettled>(typeof(FolioMailerHandler), [typeof(MailFolio)]),
                handled<MailFolio>(typeof(MailFolioHandler), [typeof(RecordFolioSent), typeof(MailFolio)]),
                handled<RecordFolioSent>(typeof(RecordFolioSentHandler), emitted: [typeof(FolioSent)])));

        model.Slices.ShouldHaveSingleItem().AdditionalEntryPoints.Select(x => x.HandlerType!.Name)
            .ShouldBe([nameof(FolioMailerHandler), nameof(MailFolioHandler)], ignoreOrder: true);
    }

    [Fact]
    public void a_handler_of_a_published_message_that_does_work_of_its_own_is_not_claimed()
    {
        var model = merged(
            declared(folioMailer),
            derived(
                handled<FolioSettled>(typeof(FolioMailerHandler), [typeof(MailFolio)]),
                // Emits an event of its own: some other slice that happens to hear MailFolio
                handled<MailFolio>(typeof(MailFolioHandler), emitted: [typeof(FolioArchived)]),
                handled<RecordFolioSent>(typeof(RecordFolioSentHandler), emitted: [typeof(FolioSent)])));

        model.Slices.Select(x => x.Name).ShouldBe(["FolioMailer", nameof(MailFolio)], ignoreOrder: true);
        model.Slices.Single(x => x.Name == "FolioMailer").AdditionalEntryPoints.ShouldHaveSingleItem()
            .HandlerType!.Name.ShouldBe(nameof(FolioMailerHandler));
    }

    [Fact]
    public void a_trigger_handler_that_publishes_something_else_is_still_left_alone()
    {
        var model = merged(
            declared(folioMailer),
            derived(
                handled<FolioSettled>(typeof(FolioMailerHandler), [typeof(NotifyAccounting)]),
                handled<RecordFolioSent>(typeof(RecordFolioSentHandler), emitted: [typeof(FolioSent)])));

        model.Slices.Select(x => x.Name).ShouldBe(["FolioMailer", nameof(FolioSettled)], ignoreOrder: true);
    }
}

public record FolioSettled(Guid BookingId);

public record MailFolio(Guid BookingId);

public record RecordFolioSent(Guid BookingId, string MessageId);

public record FolioSent(Guid BookingId);

public record FolioArchived(Guid BookingId);

public record NotifyAccounting(Guid BookingId);

public class Folio
{
    public Guid Id { get; set; }
}

public static class MailerStandIns
{
    public static class FolioMailerHandler;

    public static class MailFolioHandler;

    public static class RecordFolioSentHandler;
}
