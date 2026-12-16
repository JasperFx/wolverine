using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using Wolverine.Configuration.EventModeling.Scaffolding;
using static Wolverine.Bobcat.EventModel.Tests.PendingSpecScaffolderTests;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6684, from the code review of the Wolverine 7.2 rehearsal's ShoppingCart (round 2): what <c>scaffold</c> writes
/// <list type="number">
/// <item>for a refusal of a command only an automation issues: nothing recorded, not a throw into the error queue;</item>
/// <item>for an aggregate no slice decides against: its name and id only, no Apply methods duplicating the views;</item>
/// <item>for the lifecycle of a view read only through a GET that streams it with <c>StreamAggregate&lt;T&gt;</c>: live, no
/// snapshot;</item>
/// <item>for <c>Validate</c>: the command and the reads its guards may use, not a document the endpoint only passes on;</item>
/// </list>
/// and how the spec project's TestSupport names the external systems the application talks to.
/// </summary>
public class Bug_6684_scaffold_review_fixes : IDisposable
{
    private const string CheckedOut = "The basket has been checked out";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wolverine-6684-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string output => Path.Combine(_root, "Clinic");

    private static ScaffoldPlan scaffold(Action<EventModelBuilder> configure, string? store = null, ScaffoldDocuments? documents = null)
        => SliceScaffolder.Plan(declared(configure), new SliceScaffoldOptions
        {
            RootNamespace = "Clinic", ResolveType = resolve, WolverineHttp = true, EventStore = store, StoreAspNetCoreReferenced = true,
            Documents = documents
        });

    // The code that declares the class, wherever the scaffold put it
    private static string codeOf(ScaffoldPlan plan, string className)
        => plan.Files.Single(x => x.Code.Contains($"class {className}\n", StringComparison.Ordinal) ||
                                  x.Code.Contains($"record {className}(", StringComparison.Ordinal)).Code;

    private static string specFileOf(PendingSpecPlan plan, string file)
        => plan.Files.Single(x => x.Path.Replace('\\', '/').Split('/').Last() == file).Content;

    // ---------------------------------------------------------------- 1. an automation's refusal records nothing

    [Fact]
    public void the_command_only_an_automation_issues_records_nothing_when_a_guard_holds()
    {
        var plan = SliceScaffolder.Plan(declared(Bug_6672_scaffold_gaps.baskets),
            new SliceScaffoldOptions { RootNamespace = "Clinic", ResolveType = resolve });

        var handler = codeOf(plan, "RetireItemHandler");

        // One event, so the handler says what it appends in its signature -- nullable, as a refusal appends nothing
        handler.ShouldContain("public static ItemRetired? Handle(RetireItem command, [WriteModel] Basket basket)");
        handler.ShouldContain("// Only an automation issues RetireItem: when a guard holds, record nothing rather than throw, so a");
        handler.ShouldContain($"var theBasketHasBeenCheckedOut = false;   // TODO: when is \"{CheckedOut}\" true?");
        handler.ShouldContain("if (theBasketHasBeenCheckedOut) return null;");
        handler.ShouldNotContain("InvalidOperationException");

        plan.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.RefusalGuards && x.Subject == "RetireItem" &&
                                        x.Message.Contains("each records nothing when it holds, rather than throwing: only an automation issues RetireItem"));
    }

    [Fact]
    public void several_events_record_nothing_with_an_empty_events_to_append()
    {
        var plan = scaffold(m => m.Automation("Retire Items").InChapter("Baskets").On("ItemsRepriced")
            .Command("RetireItems").Against("Crate").Emits("ItemsRetired").Emits("RetirementNoted")
            .Refuses("The crate is closed"));

        var code = codeOf(plan, "RetireItemsHandler");
        code.ShouldContain("public static EventsToAppend Handle(RetireItems command, [WriteModel] Crate crate)");
        code.ShouldContain("if (theCrateIsClosed) return [];");
        code.ShouldNotContain("InvalidOperationException");
    }

    [Fact]
    public void a_command_handled_by_a_message_handler_of_its_own_still_throws()
    {
        var plan = scaffold(m => m.Command("CloseCrate").InChapter("Crates").TriggeredBy(TriggerKind.MessageHandler)
            .Against("Crate").Emits("CrateClosed").Refuses("The crate is closed already"));

        var code = codeOf(plan, "CloseCrateHandler");
        code.ShouldContain("if (theCrateIsClosedAlready) throw new InvalidOperationException(\"The crate is closed already\");");
    }

    [Fact]
    public void a_command_a_person_also_issues_keeps_its_refusal()
    {
        var model = declared(m =>
        {
            m.Automation("Close Idle Crates").InChapter("Crates").On("CrateIdled").Command("CloseCrate").Against("Crate")
                .Emits("CrateClosed").Refuses("The crate is closed already");
            m.Command("CloseCrate").InChapter("Crates").TriggeredBy(TriggerKind.Http).Against("Crate").Emits("CrateClosed")
                .Refuses("The crate is closed already");
        });

        SliceScaffolder.RefusalRecordsNothing(model, model.Slices.Single(x => x.Name == "Close Idle Crates")).ShouldBeFalse();
    }

    [Fact]
    public void the_refusal_specification_of_an_automations_command_expects_no_events()
    {
        var plan = PendingSpecScaffolder.Plan(request(declared(Bug_6672_scaffold_gaps.baskets), output, store: null));

        var spec = plan.Specs.Single(x => x.Spec.Identity == "RetireItem/the basket has been checked out").Spec;
        spec.Refusal.ShouldBe(CheckedOut);
        spec.RecordsNothing.ShouldBeTrue();

        var code = specFileOf(plan, "RetireItem.cs");
        var start = code.IndexOf("public async Task the_basket_has_been_checked_out()", StringComparison.Ordinal);
        var end = code.IndexOf("public async Task ", start + 1, StringComparison.Ordinal);
        var method = code[start..(end < 0 ? code.Length : end)];

        method.ShouldContain($"// Only an automation issues RetireItem, so \"{CheckedOut}\" records nothing rather than refusing");
        method.ShouldContain("await WhenReceived(Specify<RetireItem>()");
        method.ShouldContain("ThenTheActSucceeded();");
        method.ShouldContain("ThenNoEvents();");
        method.ShouldNotContain("ThenRefusedWith");
    }

    // ---------------------------------------------------------------- 2. a name-only aggregate

    private static void productReports(EventModelBuilder m)
    {
        m.Translation("GadgetStockReport").InChapter("Gadgets").Command("ExternalGadgetStocked")
            .TriggeredBy("The stock system reports", TriggerKind.External)
            .StartsOrAppendsTo("Gadget").Emits("GadgetStocked");

        m.Translation("GadgetPriceReport").InChapter("Gadgets").Command("ExternalGadgetRepriced")
            .TriggeredBy("The pricing system reports", TriggerKind.External)
            .StartsOrAppendsTo("Gadget").Emits("GadgetRepriced");

        m.View("GadgetStock").InChapter("Gadgets").From("GadgetStocked");
    }

    [Fact]
    public void an_aggregate_only_translations_append_to_names_its_stream_only()
    {
        var plan = scaffold(productReports);

        codeOf(plan, "Gadget").ShouldBe("""
            using System;

            namespace Clinic.Gadgets;

            // Only names the Gadget stream: no slice decides against it, so it folds no events. Give it state
            // and Apply methods when one does
            public class Gadget
            {
                public Guid Id { get; set; }
            }

            """.ReplaceLineEndings("\n"), StringCompareShould.IgnoreLineEndings);

        plan.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.AggregateNamesStreamOnly && x.Kind == ScaffoldNoticeKind.Wrote &&
                                        x.Message.Contains("no slice decides against the Gadget stream") &&
                                        x.Message.Contains("GadgetStocked") && x.Message.Contains("GadgetRepriced"));
    }

    [Fact]
    public void an_immutable_name_only_aggregate_is_a_record_of_its_id()
    {
        var plan = scaffold(productReports, documents: ScaffoldDocuments.Immutable);

        var code = codeOf(plan, "Gadget");
        code.ShouldContain("public record Gadget(Guid Id);");
        code.ShouldNotContain("Apply(");
        code.ShouldNotContain("Create(");
    }

    [Fact]
    public void an_aggregate_a_command_decides_against_keeps_its_apply_methods()
    {
        var plan = scaffold(m =>
        {
            productReports(m);
            m.Command("RetireGadget").InChapter("Gadgets").TriggeredBy(TriggerKind.Http).Against("Gadget").Emits("GadgetRetired")
                .Refuses("The gadget is still in stock");
        });

        var code = codeOf(plan, "Gadget");
        code.ShouldContain("public void Apply(GadgetStocked e)");
        code.ShouldContain("public void Apply(GadgetRetired e)");
        code.ShouldNotContain("Only names the Gadget stream");
        plan.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.AggregateNamesStreamOnly);
    }

    [Fact]
    public void an_existing_aggregate_nothing_decides_against_is_left_without_apply_methods()
    {
        // Article exists already, a class with only an Id; the stock and price reports only append to its stream
        var plan = SliceScaffolder.Plan(declared(m =>
        {
            m.Translation("ArticleStockReport").InChapter("Articles").Command<ExternalArticleStocked>()
                .TriggeredBy("The stock system reports", TriggerKind.External).StartsOrAppendsTo<Article>().Emits<ArticleStocked>();
            m.Translation("ArticlePriceReport").InChapter("Articles").Command<ExternalArticleRepriced>()
                .TriggeredBy("The pricing system reports", TriggerKind.External).StartsOrAppendsTo<Article>().Emits<ArticleRepriced>();
        }), new SliceScaffoldOptions { RootNamespace = "Clinic", ResolveType = resolve, FindSourceFile = _ => "Articles/Article.cs" });

        plan.Files.ShouldNotContain(x => x.InsertInto == "Article");
        plan.Notices.ShouldNotContain(x => x.Code == ScaffoldNoticeCodes.ApplyMethodsAdded);
        plan.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.AggregateNamesStreamOnly && x.Kind == ScaffoldNoticeKind.Exists &&
                                        x.Message.Contains("Article only names the stream"));
    }

    // ---------------------------------------------------------------- 3. a view read only through a streamed GET

    private static void crateContents(EventModelBuilder m)
    {
        m.Command("OpenCrate").InChapter("Crates").TriggeredBy(TriggerKind.Http).StartsStream("Crate").Emits("CrateOpened");
        m.Command("FillCrate").InChapter("Crates").TriggeredBy(TriggerKind.Http).Against("Crate").Emits("CrateFilled");
        m.View("CrateContents").InChapter("Crates").From("CrateOpened").From("CrateFilled");
        m.Query("GET /api/crate-contents/{id}").InChapter("Crates").TriggeredBy(TriggerKind.Http).Reads("CrateContents");
    }

    [Theory]
    [InlineData("marten", "IDocumentSession")]
    [InlineData("polecat", "IQuerySession")]
    [InlineData("fisher", "IQuerySession")]
    public void a_view_read_only_through_a_streamed_get_is_advised_live(string store, string session)
    {
        var plan = scaffold(crateContents, store);

        // Polecat's and Fisher's StreamAggregate<T> take a query session; Marten's takes only an IDocumentSession, as it
        // streams through IEventStoreOperations
        codeOf(plan, "CrateContentsEndpoint")
            .ShouldContain($"public static StreamAggregate<CrateContents> Get(Guid id, {session} session) => new(session, id);");

        var advice = plan.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection && x.Subject == "CrateContents (view)");
        advice.Message.ShouldContain("register the view as a live aggregation (it is read only through GET /api/crate-contents/{id}, " +
                                     "whose StreamAggregate<CrateContents> fetches the stream's latest state itself, so it needs no snapshot): " +
                                     "opts.Projections.LiveStreamAggregation<CrateContents>().");
        advice.Message.ShouldNotContain("SnapshotLifecycle");
    }

    [Fact]
    public void a_view_a_command_also_reads_keeps_the_async_advice()
    {
        var plan = scaffold(m =>
        {
            crateContents(m);
            m.Command("ShipCrate").InChapter("Crates").TriggeredBy(TriggerKind.Http).Against("Crate").Reads("CrateContents", "CrateId")
                .Emits("CrateShipped");
        }, "marten");

        plan.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection && x.Subject == "CrateContents (view)")
            .Message.ShouldContain("opts.Projections.Snapshot<CrateContents>(SnapshotLifecycle.Async)");
    }

    [Fact]
    public void a_view_streamed_without_a_known_store_keeps_the_async_advice()
    {
        // No event store known: the GET loads it with [ReadModel], which reads a snapshot when there is one
        var plan = scaffold(crateContents);

        plan.Notices.Single(x => x.Code == ScaffoldNoticeCodes.RegisterViewProjection && x.Subject == "CrateContents (view)")
            .Message.ShouldContain("opts.Projections.Snapshot<CrateContents>(SnapshotLifecycle.Async)");
    }

    // ---------------------------------------------------------------- 4. Validate takes only what its guards may use

    private static void retryPublication(EventModelBuilder m)
    {
        m.Command("RetryCrateShipment").InChapter("Crates").TriggeredBy(TriggerKind.Http)
            .Against("Crate")
            .Reads("ShippedCrate", "CrateId")
            .Reads("Courier", "CrateId")
            .Emits("CrateShipped")
            .Publishes("ShippedCrate")
            .Refuses("The crate's shipment has not failed");
    }

    [Fact]
    public void validate_leaves_out_a_document_the_endpoint_only_passes_on()
    {
        var plan = scaffold(retryPublication);
        var code = codeOf(plan, "RetryCrateShipmentEndpoint");

        // ShippedCrate is published as it is loaded; Courier is read and not published, so a guard may decide on it
        code.ShouldContain("public static IEnumerable<string> Validate(RetryCrateShipment command, Crate crate, Courier? courier)");
        code.ShouldContain("[Entity(nameof(RetryCrateShipment.CrateId))] ShippedCrate? shippedCrate");

        plan.Validations.Single(x => x.Slice == "RetryCrateShipment").Parameters.Select(x => x.Name)
            .ShouldBe(["command", "crate", "courier"]);
    }

    // ---------------------------------------------------------------- TestSupport names the external systems

    [Theory]
    [InlineData(new[] { "Inventory system" }, "the inventory system")]
    [InlineData(new[] { "Inventory system", "Pricing system" }, "the inventory and pricing systems")]
    [InlineData(new[] { "Inventory system", "Pricing system", "Order system" }, "the inventory, pricing, and order systems")]
    [InlineData(new[] { "Kitchen" }, "the Kitchen system")]
    [InlineData(new[] { "ERP system", "Order Management system" }, "the ERP and Order Management systems")]
    public void the_external_systems_read_as_a_sentence(string[] systems, string expected)
    {
        EmlangSpecWriter.ExternalSystemsPhrase(systems).ShouldBe(expected);
    }

    [Theory]
    [InlineData(1, "// The application talks to the stock system through a transport; this stubs every")]
    [InlineData(2, "// The application talks to the stock and pricing systems through a transport; this stubs every")]
    [InlineData(3, "// The application talks to the stock, pricing, and order systems through a transport; this stubs every")]
    public void test_support_names_one_two_or_three_systems_naturally(int count, string expected)
    {
        var names = new[] { "Stock system", "Pricing system", "Order system" }.Take(count).ToArray();
        var model = declared(m =>
        {
            m.Command("CountStock").InChapter("Stock").TriggeredBy(TriggerKind.MessageHandler).Against("Shelf").Emits("StockCounted");
            var slice = m.Command("PublishShelf").InChapter("Stock").TriggeredBy(TriggerKind.MessageHandler).Against("Shelf")
                .Emits("ShelfPublished");
            foreach (var name in names) slice.ExternalSystem(name, ExternalSystemDirection.Outbound);
        });

        var support = specFileOf(PendingSpecScaffolder.Plan(request(model, output)), "TestSupport.cs");
        support.ShouldContain(expected);
        support.ShouldNotContain(" system and ");

        var sentence = "the application " + expected["// The application ".Length..expected.IndexOf(';')];
        var result = new PendingSpecScaffolder().Scaffold(request(model, output, dryRun: true));
        result.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.SpecProjectCheck && x.Message.Contains(sentence));
    }
}
