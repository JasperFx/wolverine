using CoreTests.Acceptance.EventModel4832;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine;
using Wolverine.Transports.Tcp;
using Wolverine.Util;
using Xunit;

namespace CoreTests.Acceptance.EventModel6621;

// GH-6621, the 12/15 scaffold interview: what `wolverine scaffold` writes, reworked. GH-6611: one layout, the chapter's
// types deciding where a slice's new files go. The whole of it, for a ShoppingCart-sized model, is the golden fixture in
// Wolverine.Bobcat.EventModel.Tests (GoldenScaffoldTests); these are the rules one at a time.
public class event_model_scaffold_rework_6621
{
    private static EventModelDescriptor declared(Action<EventModelBuilder> configure)
    {
        var builder = new EventModelBuilder();
        configure(builder);
        return builder.Build("Shop").WithProvenance(EventModelProvenance.Declared);
    }

    private static Type? resolve(TypeDescriptor descriptor)
        => typeof(event_model_scaffold_rework_6621).Assembly.GetTypes()
            .FirstOrDefault(x => x.Namespace == typeof(event_model_scaffold_rework_6621).Namespace && x.Name == descriptor.Name);

    private static ScaffoldPlan plan(EventModelDescriptor model, Action<SliceScaffoldOptions>? configure = null)
    {
        var options = new SliceScaffoldOptions { RootNamespace = "Shop", ResolveType = resolve, WolverineHttp = false };
        configure?.Invoke(options);
        return SliceScaffolder.Plan(model, options);
    }

    private static string codeOf(ScaffoldPlan plan, params string[] path)
        => plan.Files.Single(x => x.RelativePath == Path.Combine(path)).Code.ReplaceLineEndings("\n");

    // ------------------------------------------------------------------ placeholders and comments

    [Fact]
    public void apply_methods_of_a_new_aggregate_throw_rather_than_do_nothing()
    {
        var code = codeOf(plan(declared(m => m.Command<Checkout6621>().TriggeredBy(TriggerKind.MessageHandler)
            .Against("Pantry6621").Emits<CheckedOut6621>())), "Features", "Pantry6621.cs");

        // GH-6649: CheckedOut6621 carries nothing but the stream's id, so the parameter is a discard
        code.ShouldContain("public void Apply(CheckedOut6621 _) => throw new NotImplementedException(\"TODO: Pantry6621.Apply(CheckedOut6621)\");");
        code.ShouldNotContain("// TODO: fold");
    }

    [Fact]
    public void no_banner_and_one_todo_per_decision_point()
    {
        var result = plan(declared(m => m.Command<Checkout6621>().TriggeredBy(TriggerKind.MessageHandler)
            .Against<Basket6621>().Emits<CheckedOut6621>().Refuses("The basket is empty")));

        var code = result.Files.Single().Code;
        code.ShouldNotContain("Scaffolded by");
        code.ShouldNotContain("It is yours now");
        code.ShouldNotContain("Fill this in");
        code.ShouldNotContain("One guard per refusal");

        // The guard, and the body's shape in its exception
        code.ShouldContain("var theBasketIsEmpty = false;   // TODO: when is \"The basket is empty\" true?");
        ScaffoldCompilation.Unwrapped(code).ShouldContain("TODO: Checkout6621 -- return new CheckedOut6621(...);\")");
    }

    [Fact]
    public void implicit_usings_leave_out_what_the_sdk_brings_in()
    {
        // The event's handler fans out an IEnumerable<T>, the command's decides; nothing sends OutgoingMessages
        var model = declared(m => m.Automation("Remind6621").On<CheckedOut6621>().Command<Checkout6621>()
            .Against<Basket6621>().Emits<StockAdjusted6621>());

        var implicitly = plan(model, o => o.ImplicitUsings = true).Files.Single().Code;
        implicitly.ShouldNotContain("using System;");
        implicitly.ShouldNotContain("using System.Collections.Generic;");

        // No OutgoingMessages, so no `using Wolverine;`, either way
        implicitly.ShouldNotContain("using Wolverine;");

        var explicitly = plan(model).Files.Single().Code;
        explicitly.ShouldContain("using System;");
    }

    [Fact]
    public void a_failure_event_is_the_alternative_in_the_shape_never_appended_beside_the_success()
    {
        var failing = plan(declared(m => m.Command<Checkout6621>().TriggeredBy(TriggerKind.MessageHandler)
            .Against<Basket6621>().Emits<CheckedOut6621>().Emits<CheckoutFailed6621>()));
        ScaffoldCompilation.Unwrapped(failing.Files.Single().Code)
            .ShouldContain("TODO: Checkout6621 -- var events = new EventsToAppend(); events += new CheckedOut6621(...); return events; CheckoutFailed6621 instead when it fails");

        var succeeding = plan(declared(m => m.Command<AddToBasket6621>().TriggeredBy(TriggerKind.MessageHandler)
            .Against<Basket6621>().Emits<Basket6621Created>().Emits<AddedToBasket6621>()));
        var code = ScaffoldCompilation.Unwrapped(succeeding.Files.Single().Code);
        // GH-6649: events += new X(...), one line per event, rather than nested constructor calls in an initializer
        code.ShouldContain("var events = new EventsToAppend(); events += new Basket6621Created(...); events += new AddedToBasket6621(...); return events;\");");
        code.ShouldNotContain("when it fails");
    }

    [Fact]
    public void a_tuple_returning_handler_returns_the_tuple_in_one_return()
    {
        var code = ScaffoldCompilation.Unwrapped(plan(declared(m => m.Command<Checkout6621>().TriggeredBy(TriggerKind.MessageHandler)
            .Against<Basket6621>().Emits<CheckedOut6621>().Emits<AddedToBasket6621>().Publishes<RestockShelf6621>())).Files.Single().Code);

        code.ShouldContain(
            "var events = new EventsToAppend(); events += new CheckedOut6621(...); events += new AddedToBasket6621(...); " +
            "return (events, new OutgoingMessages { new RestockShelf6621(...) });");
    }

    // ------------------------------------------------------------------ stream starts

    [Fact]
    public void a_stream_no_slice_starts_is_a_loud_notice_naming_the_slice_that_emits_its_creation_event()
    {
        var result = plan(declared(m =>
        {
            m.Command<AddToBasket6621>().TriggeredBy(TriggerKind.MessageHandler).Against<Basket6621>()
                .Emits<Basket6621Created>().Emits<AddedToBasket6621>();
            m.Command<Checkout6621>().TriggeredBy(TriggerKind.MessageHandler).Against<Basket6621>().Emits<CheckedOut6621>();
        }));

        var notice = result.Notices.First();
        notice.Code.ShouldBe(ScaffoldNoticeCodes.StreamStartUndeclared);
        notice.Kind.ShouldBe(ScaffoldNoticeKind.Warning);
        notice.Subject.ShouldBe("Basket6621 (aggregate)");
        notice.Message.ShouldContain("'AddToBasket6621' emits Basket6621Created");
        notice.Message.ShouldContain("Declare .StartsStream<Basket6621>()");
        result.Notices.Count(x => x.Code == ScaffoldNoticeCodes.StreamStartUndeclared).ShouldBe(1);
    }

    [Fact]
    public void a_declared_stream_start_is_no_notice()
    {
        var result = plan(declared(m =>
        {
            m.Command<AddToBasket6621>().TriggeredBy(TriggerKind.MessageHandler).StartsStream<Basket6621>().Emits<Basket6621Created>();
            m.Command<Checkout6621>().TriggeredBy(TriggerKind.MessageHandler).Against<Basket6621>().Emits<CheckedOut6621>();
        }));

        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.StreamStartUndeclared);
    }

    // ------------------------------------------------------------------ queries

    [Fact]
    public void a_query_of_a_single_stream_view_is_a_read_model_endpoint_named_for_the_view()
    {
        var result = plan(declared(m =>
        {
            m.View<BasketItems6621>().From<AddedToBasket6621>();
            m.Query<BasketItems6621>("GET /api/baskets/{basketId}").TriggeredBy(TriggerKind.Http);
        }), o => o.WolverineHttp = true);

        var code = codeOf(result, "Features", "BasketItems6621Endpoint.cs");
        code.ShouldContain("public static class BasketItems6621Endpoint");
        code.ShouldContain("public static BasketItems6621 Get([ReadModel(\"basketId\")] BasketItems6621 basketItems6621) => basketItems6621;");
    }

    [Fact]
    public void a_query_of_a_multi_stream_view_loads_the_document_with_entity()
    {
        var result = plan(declared(m =>
        {
            m.View<BasketItems6621>().From<AddedToBasket6621>().AsMultiStream();
            m.Query<BasketItems6621>("GET /api/baskets/{basketId}").TriggeredBy(TriggerKind.Http);
        }), o => o.WolverineHttp = true);

        codeOf(result, "Features", "BasketItems6621Endpoint.cs")
            .ShouldContain("public static BasketItems6621 Get([Entity(\"basketId\")] BasketItems6621 basketItems6621) => basketItems6621;");
    }

    // ------------------------------------------------------------------ view lifecycle (JasperFx 3.27)

    [Theory]
    [InlineData("Inline", "SnapshotLifecycle.Inline")]
    [InlineData("Async", "SnapshotLifecycle.Async")]
    [InlineData("Live", "opts.Projections.LiveStreamAggregation<BasketItems6621>()")]
    public void a_declared_view_lifecycle_is_the_advice(string lifecycle, string advice)
    {
        var result = plan(declared(m => m.View<BasketItems6621>().From<AddedToBasket6621>()
            .Lifecycle(Enum.Parse<ViewLifecycle>(lifecycle))));

        var notice = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
        notice.Message.ShouldContain(advice);
        notice.Message.ShouldContain("(as the model declares)");
        if (lifecycle == "Live") notice.Message.ShouldNotContain("Snapshot<");
    }

    [Fact]
    public void an_undeclared_view_an_automation_reads_is_advised_inline()
    {
        var result = plan(declared(m =>
        {
            m.View<BasketItems6621>().From<AddedToBasket6621>();
            m.Automation("Restock6621").On<CheckedOut6621>().Reads<BasketItems6621>().Command<Checkout6621>();
        }));

        var notice = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection);
        notice.Message.ShouldContain("opts.Projections.Snapshot<BasketItems6621>(SnapshotLifecycle.Inline)");
        notice.Message.ShouldContain("the automation 'Restock6621' reads it");
    }

    [Fact]
    public void an_undeclared_view_nothing_reads_is_advised_async()
    {
        var result = plan(declared(m => m.View<BasketItems6621>().From<AddedToBasket6621>()));

        result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection)
            .Message.ShouldContain("opts.Projections.Snapshot<BasketItems6621>(SnapshotLifecycle.Async)");
    }

    // ------------------------------------------------------------------ keyed reads (JasperFx 3.27)

    [Fact]
    public void a_read_keyed_by_a_member_of_the_command_is_an_entity_by_that_member()
    {
        var result = plan(declared(m => m.Command<AddToBasket6621>().TriggeredBy(TriggerKind.MessageHandler)
            .Against<Basket6621>().Reads<Stock6621, AddToBasket6621>(x => x.ProductId).Emits<AddedToBasket6621>()));

        var code = result.Files.Single().Code;
        code.ShouldContain("[Entity(nameof(AddToBasket6621.ProductId))] Stock6621? stock6621");
        code.ShouldNotContain("Required = false");
        code.ShouldNotContain("TODO: read the Stock6621");
        result.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ReadWithoutIdentity);

        ScaffoldCompilation.Errors(result.Files).ShouldBeEmpty();
    }

    // ------------------------------------------------------------------ translations (GH-6610)

    [Fact]
    public void a_translation_is_a_message_handler_of_the_external_message()
    {
        var result = plan(declared(m => m.Translation("Stock Reported 6621").Command<StockReported6621>()
            .TriggeredBy("The warehouse reports", TriggerKind.External)
            .ExternalSystem("Warehouse", ExternalSystemDirection.Inbound)
            .Against<Stock6621>().Emits<StockAdjusted6621>()));

        var code = codeOf(result, "Features", "StockReported6621.cs");
        code.ShouldContain("public static class StockReported6621Handler");
        // GH-6649 (GH-6648): it records the report as reported, so it appends without loading the Stock6621
        code.ShouldContain("public static AppendEvents<Stock6621> Handle(StockReported6621 command)");
        ScaffoldCompilation.Unwrapped(code).ShouldContain(
            "return Storage.AppendEvents<Stock6621>(command.Stock6621Id, new StockAdjusted6621(...));");
        code.ShouldNotContain("[WriteModel] Stock6621 stock6621");
        ScaffoldCompilation.Errors(result.Files.Where(x => x.InsertInto is null)).ShouldBeEmpty();

        // A refusal is a decision on the aggregate's state, so a translation that declares one keeps its [WriteModel]
        var refusing = codeOf(plan(declared(m => m.Translation("Stock Reported 6621").Command<StockReported6621>()
            .TriggeredBy("The warehouse reports", TriggerKind.External)
            .Against<Stock6621>().Emits<StockAdjusted6621>().Refuses("The stock is closed"))), "Features", "StockReported6621.cs");
        refusing.ShouldContain("public static StockAdjusted6621 Handle(StockReported6621 command, [WriteModel] Stock6621 stock6621)");

        var listener = result.Notices.Single(x => x.Code == ScaffoldNoticeCodes.TranslationListener);
        // GH-6636: a plain listener naming the system, no interop mapper by default; the mappers are a choice to make
        // only when the system is not a Wolverine application
        listener.Message.ShouldContain("opts.ListenToKafkaTopic(\"...\").ExternalSystem(\"Warehouse\").");
        listener.Message.ShouldNotContain(".ReceiveRawJson<StockReported6621>().ExternalSystem(");
        listener.Message.ShouldContain(
            "If Warehouse is not a Wolverine application, choose how its messages are read (ReceiveRawJson<StockReported6621>(), CloudEvents, NServiceBus or MassTransit interop) before wiring it.");
        result.Notices.ShouldNotContain(x => x.Subject == "Stock Reported 6621" && x.Code == ScaffoldNoticeCodes.NothingToScaffold);
    }

    // ------------------------------------------------------------------ one layout (GH-6611)

    [Fact]
    public void a_new_slice_file_goes_where_the_chapters_types_are_declared()
    {
        var result = plan(declared(m =>
        {
            m.Command<Checkout6621>().InChapter("Baskets").TriggeredBy(TriggerKind.MessageHandler)
                .Against<Basket6621>().Emits<CheckedOut6621>();

            // An event-triggered automation of the same chapter: no type of its own resolves to a file
            m.Automation("Restock6621").InChapter("Baskets").On<CheckedOut6621>().Command<RestockShelf6621>();
        }), o => o.FindSourceFile = type => type == typeof(Basket6621) ? Path.Combine("Baskets", "Basket6621.cs") : null);

        var automation = codeOf(result, "Baskets", "Restock6621.cs");
        automation.ShouldContain($"namespace {typeof(Basket6621).Namespace};");
        result.Files.ShouldNotContain(x => x.RelativePath.StartsWith(SliceScaffolder.FeaturesFolder, StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------ what the command reads off the application

    [Fact]
    public void implicit_usings_are_read_off_the_one_project_in_the_directory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "wolverine-6621-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            ScaffoldCommand.ImplicitUsingsIn(directory).ShouldBeFalse();

            File.WriteAllText(Path.Combine(directory, "App.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk.Web\"><PropertyGroup><ImplicitUsings>enable</ImplicitUsings></PropertyGroup></Project>");
            ScaffoldCommand.ImplicitUsingsIn(directory).ShouldBeTrue();

            File.WriteAllText(Path.Combine(directory, "App.csproj"),
                "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><ImplicitUsings>disable</ImplicitUsings></PropertyGroup></Project>");
            ScaffoldCommand.ImplicitUsingsIn(directory).ShouldBeFalse();
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void the_external_transports_are_the_ones_the_host_listens_or_publishes_on()
    {
        var options = new WolverineOptions();
        ScaffoldCommand.ExternalTransportsOf(options).ShouldBeEmpty();

        options.ListenAtPort(PortFinder.GetAvailablePort());
        ScaffoldCommand.ExternalTransportsOf(options).ShouldBe(["TCP Sockets"]);
    }

    [Fact]
    public void features_is_the_fallback_when_nothing_resolves_to_a_file()
    {
        var result = plan(declared(m => m.Automation("Restock6621").InChapter("Baskets").On<CheckedOut6621>().Command<RestockShelf6621>()));

        codeOf(result, "Features", "Baskets", "Restock6621.cs").ShouldContain("namespace Shop.Baskets;");
    }
}

public record AddToBasket6621(Guid Basket6621Id, Guid ProductId);

public record Checkout6621(Guid Basket6621Id);

public record Basket6621Created(Guid Basket6621Id);

public record AddedToBasket6621(Guid Basket6621Id, Guid ProductId);

public record CheckedOut6621(Guid Basket6621Id);

public record CheckoutFailed6621(Guid Basket6621Id);

public record RestockShelf6621(Guid ProductId);

public record StockReported6621(Guid Stock6621Id, int Quantity);

public record StockAdjusted6621(Guid Stock6621Id, int Quantity);

public class Basket6621
{
    public Guid Id { get; set; }
}

public class BasketItems6621
{
    public Guid Id { get; set; }
}

public class Stock6621
{
    public Guid Id { get; set; }
}
