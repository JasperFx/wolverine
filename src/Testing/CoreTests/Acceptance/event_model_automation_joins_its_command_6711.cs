using CoreTests.Acceptance.EventModel4832;
using JasperFx.CodeGeneration;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance.EventModel6711;

using static StandIns;

// GH-6711 (the HotelManagement take 2 rehearsal). A declared Automation("FolioSettler").On<CheckedOut>().Command<SettleFolio>()
// is not named for its command, so the GH-4831 trigger join gave the automation's name to the handler of CheckedOut, the
// handler of SettleFolio stayed a stray "(no chapter)" slice, and the merge reported "CommandType: wolverine claims
// CheckedOut; FoliosModel claims SettleFolio". An automation hearing two events (On<A>().On<B>()) left both trigger
// handlers stray. The command an automation issues is now a join of its own, and every event it hears claims its handler.
public class event_model_automation_joins_its_command_6711
{
    private const string ModelName = "Hotel6711";

    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build(ModelName).WithProvenance(EventModelProvenance.Declared);
    }

    private static EventModelDescriptor derived(params EventModelSliceDescriptor[] slices)
        => new EventModelDescriptor(ModelName, slices).WithProvenance(EventModelProvenance.Derived);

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

    // As the export aligns them: names first, then the declared pattern (GH-6553)
    private static EventModelDescriptor merged(params EventModelDescriptor[] descriptors)
        => EventModelDescriptor.Merge(ModelName,
            EventModelSliceAlignment.AlignDeclaredPatterns(EventModelSliceAlignment.AlignSliceNames(descriptors), _ => false));

    // The HotelManagement declarations, each in its own chapter
    private static void folioSettler(EventModelBuilder m)
    {
        m.InDomain("Hotel").InChapter("Folios");
        m.Automation("FolioSettler")
            .On<CheckedOut>()
            .Command<SettleFolio>()
            .Decides<SettlementDecision>().ByTag<BookingId>(nameof(SettleFolio.BookingId))
            .Emits<FolioSettled>().TaggedBy<BookingId>();
    }

    private static void availabilityMaintainer(EventModelBuilder m)
    {
        m.InDomain("Hotel").InChapter("Availability");
        m.Automation("AvailabilityMaintainer")
            .On<BookingWindowExtended>()
            .On<RoomAdded>()
            .Command<RollAvailability>()
            .Decides<RollAvailabilityDecision>().ByTag<RoomNumber>(nameof(RollAvailability.RoomNumber))
            .Emits<AvailabilityRolled>().TaggedBy<RoomNumber>();
    }

    private static void archiveOnPriceChange(EventModelBuilder m)
    {
        m.InDomain("Shop").InChapter("Carts");
        m.Automation("ArchiveOnPriceChange")
            .On<PriceChanged>()
            .Command<ArchiveItem>()
            .Against<Cart>()
            .Emits<ItemArchived>();
    }

    private static void hotel(EventModelBuilder m)
    {
        folioSettler(m);
        availabilityMaintainer(m);
        archiveOnPriceChange(m);
    }

    [Fact]
    public void a_dcb_automation_not_named_for_its_command_joins_the_commands_handler_and_claims_its_trigger_handler()
    {
        var model = merged(
            declared(folioSettler),
            derived(
                handled<CheckedOut>(typeof(CheckedOutHandler), typeof(SettleFolio)),
                handled<SettleFolio>(typeof(SettleFolioHandler))));

        var slice = model.Slices.ShouldHaveSingleItem();
        slice.Name.ShouldBe("FolioSettler");
        slice.CommandType!.Name.ShouldBe(nameof(SettleFolio));
        slice.HandlerType!.Name.ShouldBe(nameof(SettleFolioHandler));
        slice.AdditionalEntryPoints.ShouldHaveSingleItem().HandlerType!.Name.ShouldBe(nameof(CheckedOutHandler));

        hotspotsOf(model).ShouldBeEmpty();
    }

    [Fact]
    public void an_automation_hearing_two_events_claims_the_handler_of_each()
    {
        var model = merged(
            declared(availabilityMaintainer),
            derived(
                handled<BookingWindowExtended>(typeof(AvailabilityMaintainerAutomationHandler), typeof(RollAvailability)),
                handled<RoomAdded>(typeof(AvailabilityMaintainerAutomationHandler), typeof(RollAvailability)),
                handled<RollAvailability>(typeof(RollAvailabilityHandler))));

        var slice = model.Slices.ShouldHaveSingleItem();
        slice.Name.ShouldBe("AvailabilityMaintainer");
        slice.HandlerType!.Name.ShouldBe(nameof(RollAvailabilityHandler));

        // One class, one method name: the two trigger handlers are one entry point
        slice.AdditionalEntryPoints.ShouldHaveSingleItem().HandlerType!.Name.ShouldBe(nameof(AvailabilityMaintainerAutomationHandler));
    }

    [Fact]
    public void an_automation_hearing_two_events_handled_by_two_classes_records_both()
    {
        var model = merged(
            declared(availabilityMaintainer),
            derived(
                handled<BookingWindowExtended>(typeof(BookingWindowExtendedHandler), typeof(RollAvailability)),
                handled<RoomAdded>(typeof(RoomAddedHandler)),
                handled<RollAvailability>(typeof(RollAvailabilityHandler))));

        model.Slices.ShouldHaveSingleItem().AdditionalEntryPoints.Select(x => x.HandlerType!.Name)
            .ShouldBe([nameof(BookingWindowExtendedHandler), nameof(RoomAddedHandler)], ignoreOrder: true);
    }

    [Fact]
    public void an_against_automation_not_named_for_its_command_folds_too()
    {
        var model = merged(
            declared(archiveOnPriceChange),
            derived(
                handled<PriceChanged>(typeof(PriceChangedHandler), typeof(ArchiveItem)),
                handled<ArchiveItem>(typeof(ArchiveItemHandler))));

        var slice = model.Slices.ShouldHaveSingleItem();
        slice.Name.ShouldBe("ArchiveOnPriceChange");
        slice.HandlerType!.Name.ShouldBe(nameof(ArchiveItemHandler));
        slice.AdditionalEntryPoints.ShouldHaveSingleItem().HandlerType!.Name.ShouldBe(nameof(PriceChangedHandler));
    }

    [Fact]
    public void a_command_a_declared_command_slice_handles_stays_with_that_slice()
    {
        // The scaffold writes the command's handler for the Command<C>() slice, and only the trigger handler for the
        // automation (GH-6602), so the command's handler is not the automation's to take
        var model = merged(
            declared(m =>
            {
                m.Automation("ArchiveOnPriceChange").On<PriceChanged>().Command<ArchiveItem>().Against<Cart>().Emits<ItemArchived>();
                m.Command<ArchiveItem>().TriggeredBy(TriggerKind.MessageHandler).Against<Cart>().Emits<ItemArchived>();
            }),
            derived(
                handled<PriceChanged>(typeof(PriceChangedHandler), typeof(ArchiveItem)),
                handled<ArchiveItem>(typeof(ArchiveItemHandler))));

        model.Slices.Select(x => x.Name).ShouldBe(["ArchiveOnPriceChange", nameof(ArchiveItem)], ignoreOrder: true);
        model.Slices.Single(x => x.Name == "ArchiveOnPriceChange").HandlerType!.Name.ShouldBe(nameof(PriceChangedHandler));
        model.Slices.Single(x => x.Name == nameof(ArchiveItem)).HandlerType!.Name.ShouldBe(nameof(ArchiveItemHandler));
    }

    [Fact]
    public void a_command_two_automations_issue_joins_neither()
    {
        var model = merged(
            declared(m =>
            {
                m.Automation("ArchiveOnPriceChange").On<PriceChanged>().Command<ArchiveItem>();
                m.Automation("ArchiveOnRoomAdded").On<RoomAdded>().Command<ArchiveItem>();
            }),
            derived(handled<ArchiveItem>(typeof(ArchiveItemHandler))));

        model.Slices.Select(x => x.Name)
            .ShouldBe(["ArchiveOnPriceChange", "ArchiveOnRoomAdded", nameof(ArchiveItem)], ignoreOrder: true);
    }

    // What the HotelManagement rehearsal did: scaffold the declared model, then describe the code the scaffold wrote

    private static ScaffoldPlan scaffold(EventModelDescriptor model)
        => SliceScaffolder.Plan(model, new SliceScaffoldOptions
        {
            RootNamespace = "Hotel6711",
            WolverineHttp = false,
            ResolveType = descriptor => typeof(event_model_automation_joins_its_command_6711).Assembly.GetTypes()
                .FirstOrDefault(x => !x.IsNested &&
                                     x.Namespace == typeof(event_model_automation_joins_its_command_6711).Namespace &&
                                     x.Name == descriptor.Name)
        });

    private static async Task<EventModelDescriptor> describe(Action<EventModelBuilder> declare, IEnumerable<Type> handlers)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            // As describe-event-model builds the host: never started
            using var host = Host.CreateDefaultBuilder()
                .ConfigureServices(services => services.AddEventModel(ModelName, declare))
                .UseWolverine(opts =>
                {
                    opts.ServiceName = ModelName;
                    var discovery = opts.Discovery.DisableConventionalDiscovery();
                    foreach (var handler in handlers) discovery.IncludeType(handler);
                })
                .Build();

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            return await WolverineEventModelExport.AssembleAsync(host.Services, ModelName, TestContext.Current.CancellationToken);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private static Type[] scaffoldedHandlers(Action<EventModelBuilder> declare)
    {
        var plan = scaffold(declared(declare));
        var assembly = ScaffoldCompilation.Load(plan.Files.Where(x => x.InsertInto is null && x.AppendClass is null));
        return assembly.GetTypes().Where(x => x.IsClass && x.Name.EndsWith("Handler", StringComparison.Ordinal)).ToArray();
    }

    private static IEnumerable<string> hotspotsOf(EventModelDescriptor model)
        => model.Hotspots.Concat(model.Slices.SelectMany(x => x.Hotspots))
            .Where(x => x.Origin == HotspotOrigin.SourceDisagreement)
            .Select(x => x.Text);

    [Fact]
    public async Task scaffold_then_describe_a_dcb_automation_and_nothing_is_stray()
    {
        var handlers = scaffoldedHandlers(folioSettler);
        handlers.Select(x => x.Name).ShouldBe(["CheckedOutHandler", "SettleFolioHandler"], ignoreOrder: true);

        var model = await describe(folioSettler, handlers);

        var slice = model.Slices.ShouldHaveSingleItem();
        slice.Name.ShouldBe("FolioSettler");
        slice.Chapter.ShouldBe("Folios");
        slice.HandlerType!.Name.ShouldBe("SettleFolioHandler");
        slice.AdditionalEntryPoints.ShouldHaveSingleItem().HandlerType!.Name.ShouldBe("CheckedOutHandler");
        hotspotsOf(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task scaffold_then_describe_an_automation_hearing_two_events_and_nothing_is_stray()
    {
        var handlers = scaffoldedHandlers(availabilityMaintainer);
        handlers.Select(x => x.Name).ShouldBe(["AvailabilityMaintainerAutomationHandler", "RollAvailabilityHandler"], ignoreOrder: true);

        var model = await describe(availabilityMaintainer, handlers);

        var slice = model.Slices.ShouldHaveSingleItem();
        slice.Name.ShouldBe("AvailabilityMaintainer");
        slice.Chapter.ShouldBe("Availability");
        slice.HandlerType!.Name.ShouldBe("RollAvailabilityHandler");
        slice.AdditionalEntryPoints.ShouldHaveSingleItem().HandlerType!.Name.ShouldBe("AvailabilityMaintainerAutomationHandler");
        hotspotsOf(model).ShouldBeEmpty();
    }

    [Fact]
    public async Task scaffold_then_describe_the_whole_model_and_every_slice_is_in_a_chapter()
    {
        var handlers = scaffoldedHandlers(hotel);

        var model = await describe(hotel, handlers);

        model.Slices.Select(x => x.Name)
            .ShouldBe(["FolioSettler", "AvailabilityMaintainer", "ArchiveOnPriceChange"], ignoreOrder: true);
        model.Slices.ShouldAllBe(x => x.Chapter != null);
        hotspotsOf(model).ShouldBeEmpty();
    }
}

public readonly record struct BookingId(Guid Value);

public readonly record struct RoomNumber(int Value);

public record CheckedOut(BookingId BookingId);

public record SettleFolio(BookingId BookingId);

public record FolioSettled(BookingId BookingId, decimal Total);

public class SettlementDecision
{
    public bool Settled { get; set; }
}

public record BookingWindowExtended(DateOnly WeekOf);

public record RoomAdded(RoomNumber RoomNumber);

public record RollAvailability(RoomNumber RoomNumber, DateOnly ThroughNight);

public record AvailabilityRolled(RoomNumber RoomNumber, DateOnly ThroughNight);

public class RollAvailabilityDecision
{
    public DateOnly? SeededThrough { get; set; }
}

public record PriceChanged(Guid ProductId);

public record ArchiveItem(Guid CartId, Guid ProductId);

public record ItemArchived(Guid CartId);

public class Cart
{
    public Guid Id { get; set; }
}

// Stand-ins for the handlers the descriptor-only tests name; never registered with a host. Nested, so the scaffold, which
// resolves the model's types among this namespace's top-level types, never finds an existing CheckedOutHandler
public static class StandIns
{
    public static class CheckedOutHandler;

    public static class SettleFolioHandler;

    public static class AvailabilityMaintainerAutomationHandler;

    public static class BookingWindowExtendedHandler;

    public static class RoomAddedHandler;

    public static class RollAvailabilityHandler;

    public static class PriceChangedHandler;

    public static class ArchiveItemHandler;
}
