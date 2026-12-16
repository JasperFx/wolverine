using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using Wolverine.Configuration.EventModeling.Scaffolding;
using static Wolverine.Bobcat.EventModel.Tests.PendingSpecScaffolderTests;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6672, from the Wolverine 7.2 release rehearsal (round 2, ShoppingCart from scratch): four gaps in what
/// <c>scaffold</c> and <c>scaffold --pending-specs</c> write from a model with examples.
/// <list type="number">
/// <item>A refusal specification arranged the stream the command only reads (the article whose stock it checks) as the
/// act's stream: <c>GivenEvents&lt;Article&gt;</c> plus <c>GivenEventsOn&lt;Basket&gt;</c>. It is now
/// <c>GivenEvents&lt;Basket&gt;</c> plus <c>GivenContext&lt;Article&gt;</c>.</item>
/// <item>The refusal and no-op examples of the command an automation issues got no specification; only the trigger's
/// did.</item>
/// <item>A read keyed by the automation's command, <c>Reads&lt;CheckedOutBasket, SendBasket&gt;(x =&gt; x.BasketId)</c>,
/// was put on the trigger's handler rather than the command's, which needs it.</item>
/// <item>The values of the model's examples never reached the specifications, only their event types.</item>
/// </list>
/// </summary>
public class Bug_6672_scaffold_gaps : IDisposable
{
    private const string BasketFull = "The basket already holds 3 items";
    private const string OutOfStock = "The article is out of stock";
    private const string CheckedOut = "The basket has been checked out";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wolverine-6672-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string output => Path.Combine(_root, "Clinic");

    private static string fileOf(PendingSpecPlan plan, string file)
        => plan.Files.Single(x => x.Path.EndsWith("/" + file, StringComparison.Ordinal)).Content;

    internal static void baskets(EventModelBuilder m)
    {
        m.Command<PutInBasket>().InChapter("Baskets").TriggeredBy(TriggerKind.MessageHandler)
            .Reads<ArticleStock, PutInBasket>(x => x.ArticleId)
            .StartsOrAppendsTo<Basket>()
            .Emits<BasketCreated>()
            .Emits<ItemPutInBasket>()
            .Refuses(BasketFull)
            .Refuses(OutOfStock)
            .LinksToSpecification("PutInBasket/the first item starts the basket", example(
                [given<ArticleStocked>(("ArticleId", "A1"), ("Stock", "5"))],
                when<PutInBasket>(("BasketId", "B1"), ("ItemId", "I1"), ("ArticleId", "A1"), ("Price", "10")),
                then<BasketCreated>(("BasketId", "B1")),
                then<ItemPutInBasket>(("BasketId", "B1"), ("ItemId", "I1"), ("ArticleId", "A1"), ("Price", "10"))))
            .LinksToSpecification("PutInBasket/an item is put in a basket that exists", example(
                [given<ArticleStocked>(("ArticleId", "A1"), ("Stock", "5")), given<BasketCreated>(("BasketId", "B1")),
                 given<ItemPutInBasket>(("BasketId", "B1"), ("ItemId", "I1"), ("ArticleId", "A1"))],
                when<PutInBasket>(("BasketId", "B1"), ("ItemId", "I2"), ("ArticleId", "A1"), ("Price", "12.5")),
                then<ItemPutInBasket>(("BasketId", "B1"), ("ItemId", "I2"), ("ArticleId", "A1"), ("Price", "12.5"))))
            .LinksToSpecification("PutInBasket/a fourth item is refused", example(
                [given<ArticleStocked>(("ArticleId", "A1"), ("Stock", "5")), given<BasketCreated>(("BasketId", "B1")),
                 given<ItemPutInBasket>(("ItemId", "I1")), given<ItemPutInBasket>(("ItemId", "I2")), given<ItemPutInBasket>(("ItemId", "I3"))],
                when<PutInBasket>(("BasketId", "B1"), ("ItemId", "I4"), ("ArticleId", "A1")),
                refused(BasketFull)))
            .LinksToSpecification("PutInBasket/an article nobody stocked is refused", example(
                [],
                when<PutInBasket>(("BasketId", "B1"), ("ItemId", "I1"), ("ArticleId", "A9")),
                refused(OutOfStock)));

        m.Command<CheckOutBasket>().InChapter("Baskets").TriggeredBy(TriggerKind.MessageHandler)
            .Against<Basket>().Emits<BasketCheckedOut>();

        m.Translation("ArticleStockReport").InChapter("Articles").Command<ExternalArticleStocked>()
            .TriggeredBy("The stock system reports", TriggerKind.External)
            .StartsOrAppendsTo<Article>().Emits<ArticleStocked>();

        m.Translation("ArticlePriceReport").InChapter("Articles").Command<ExternalArticleRepriced>()
            .TriggeredBy("The pricing system reports", TriggerKind.External)
            .StartsOrAppendsTo<Article>().Emits<ArticleRepriced>();

        m.Automation("RetireItem").InChapter("Baskets")
            .On<ArticleRepriced>()
            .Reads<BasketsWithArticles>()
            .Command<RetireItem>()
            .Against<Basket>()
            .Emits<ItemRetired>()
            .Refuses(CheckedOut)
            .LinksToSpecification("RetireItem/an open basket's item is retired", example(
                [given<BasketCreated>(("BasketId", "B1")), given<ItemPutInBasket>(("ItemId", "I1"), ("ArticleId", "A1"))],
                when<RetireItem>(("BasketId", "B1"), ("ArticleId", "A1")),
                then<ItemRetired>(("BasketId", "B1"), ("ItemId", "I1"))))
            .LinksToSpecification("RetireItem/a checked out basket is refused", example(
                [given<BasketCreated>(("BasketId", "B1")), given<ItemPutInBasket>(("ItemId", "I1"), ("ArticleId", "A1")),
                 given<BasketCheckedOut>(("BasketId", "B1"))],
                when<RetireItem>(("BasketId", "B1"), ("ArticleId", "A1")),
                refused(CheckedOut)))
            .LinksToSpecification("RetireItem/an item no longer in the basket is not retired", example(
                [given<BasketCreated>(("BasketId", "B1"))],
                when<RetireItem>(("BasketId", "B1"), ("ArticleId", "A1")),
                SpecificationOutcomeDescriptor.NothingEmitted()));

        m.Automation("SendBasket").InChapter("Baskets")
            .On<BasketCheckedOut>()
            .Reads<CheckedOutBasket, SendBasket>(x => x.BasketId)
            .Command<SendBasket>()
            .Against<Basket>()
            .Emits<BasketSent>();

        m.View<ArticleStock>().From<ArticleStocked>();
        m.View<BasketsWithArticles>().From<BasketCreated>().From<ItemPutInBasket>().From<ItemRetired>();
        m.View<CheckedOutBasket>().From<BasketCheckedOut>();
    }

    private static SpecificationBody example(GivenEventDescriptor[] given, SpecificationActDescriptor when,
        params SpecificationOutcomeDescriptor[] then) => new()
    {
        GivenEvents = given,
        Act = when,
        Outcomes = then
    };

    private static GivenEventDescriptor given<T>(params (string Field, string Value)[] values)
        => new(typeof(T).Name) { Values = values.ToDictionary(x => x.Field, x => x.Value) };

    private static SpecificationActDescriptor when<T>(params (string Field, string Value)[] values)
        => SpecificationActDescriptor.MessageReceived(typeof(T).Name, values.ToDictionary(x => x.Field, x => x.Value));

    private static SpecificationOutcomeDescriptor then<T>(params (string Field, string Value)[] values)
        => SpecificationOutcomeDescriptor.EventEmitted(typeof(T).Name, values.ToDictionary(x => x.Field, x => x.Value));

    private static SpecificationOutcomeDescriptor refused(string reason) => SpecificationOutcomeDescriptor.Refusal(reason);

    private PendingSpecPlan plan() => PendingSpecScaffolder.Plan(request(declared(baskets), output, store: null));

    // Each test method's body, by its name, with a partial written over several lines joined into one and runs of spaces
    // (a values table's padding) made one
    private static string method(string code, string name)
    {
        var start = code.IndexOf($"public async Task {name}()", StringComparison.Ordinal);
        start.ShouldBeGreaterThan(-1, $"no specification named {name} in:\n{code}");
        var end = code.IndexOf("public async Task ", start + 1, StringComparison.Ordinal);
        var body = end < 0 ? code[start..] : code[start..end];
        body = System.Text.RegularExpressions.Regex.Replace(body, @"\s*\n\s*\.With\(", ".With(");
        return System.Text.RegularExpressions.Regex.Replace(body, @" {2,}", " ");
    }

    // ---------------------------------------------------------------- 1. the read stream is context

    [Fact]
    public void a_refusal_arranges_the_stream_it_only_reads_as_context_and_its_own_stream_as_the_acts()
    {
        var refusal = method(fileOf(plan(), "PutInBasket.cs"), "the_basket_already_holds_3_items");

        refusal.ShouldContain("await GivenEvents<Basket>(theBasket,");
        refusal.ShouldContain("await GivenContext<Article>(theArticle,");
        refusal.ShouldNotContain("GivenEventsOn<");
        refusal.ShouldNotContain("GivenEvents<Article>");

        // The act's stream is arranged first
        refusal.IndexOf("GivenEvents<Basket>", StringComparison.Ordinal)
            .ShouldBeLessThan(refusal.IndexOf("GivenContext<Article>", StringComparison.Ordinal));
    }

    [Fact]
    public void a_stream_start_that_only_reads_another_stream_still_expects_the_stream_it_starts()
    {
        var start = method(fileOf(plan(), "PutInBasket.cs"), "put_in_basket");

        start.ShouldContain("await GivenContext<Article>(theArticle,");
        start.ShouldNotContain("GivenEvents<Article>");
    }

    // ---------------------------------------------------------------- 2. the automation's command

    [Fact]
    public void the_command_an_automation_issues_gets_a_specification_per_refusal_and_per_example_that_records_nothing()
    {
        var result = plan();

        result.Specs.Where(x => x.Spec.Slice == "RetireItem").Select(x => x.Spec.Identity).ShouldBe([
            "RetireItem/retire item",
            "RetireItem/the basket has been checked out",
            "RetireItem/an item no longer in the basket is not retired"
        ]);
        result.Specs.Single(x => x.Spec.Identity == "RetireItem/the basket has been checked out").Spec.Refusal.ShouldBe(CheckedOut);
        result.Specs.Single(x => x.Spec.Identity == "RetireItem/an item no longer in the basket is not retired").Spec.RecordsNothing.ShouldBeTrue();

        var code = fileOf(result, "RetireItem.cs");

        // The trigger's specification is as before: the event in, the command it caused
        method(code, "retire_item").ShouldContain("await WhenReceived(Specify<ArticleRepriced>());");

        // The command's own decisions act on the command, on the basket the example arranges
        var refusal = method(code, "the_basket_has_been_checked_out");
        refusal.ShouldContain("await GivenEvents<Basket>(theBasket,");
        refusal.ShouldContain("Specify<BasketCheckedOut>()");
        refusal.ShouldContain("await WhenReceived(Specify<RetireItem>()");
        // GH-6684: only the automation issues RetireItem, so its refusal records nothing rather than refusing
        refusal.ShouldContain("ThenNoEvents();");
        refusal.ShouldNotContain("ThenRefusedWith");
        refusal.ShouldNotContain("ArticleRepriced");

        var nothing = method(code, "an_item_no_longer_in_the_basket_is_not_retired");
        nothing.ShouldContain("await WhenReceived(Specify<RetireItem>()");
        nothing.ShouldContain("ThenTheActSucceeded();");
        nothing.ShouldContain("ThenNoEvents();");
        nothing.ShouldNotContain("ArticleRepriced");
    }

    // ---------------------------------------------------------------- 3. the keyed read on the command's handler

    [Fact]
    public void a_read_keyed_by_the_automations_command_is_loaded_by_the_commands_handler()
    {
        var model = declared(baskets);
        var scaffolded = SliceScaffolder.Plan(model, new SliceScaffoldOptions { RootNamespace = "Clinic", ResolveType = resolve });

        var code = string.Join("\n", scaffolded.Files.Where(x => x.Code.Contains("class SendBasketHandler") ||
                                                                 x.Code.Contains("class BasketCheckedOutHandler")).Select(x => x.Code));

        var trigger = code[code.IndexOf("class BasketCheckedOutHandler", StringComparison.Ordinal)..];
        trigger = trigger.Contains("class SendBasketHandler") ? trigger[..trigger.IndexOf("class SendBasketHandler", StringComparison.Ordinal)] : trigger;
        trigger.ShouldNotContain("CheckedOutBasket");

        var command = code[code.IndexOf("class SendBasketHandler", StringComparison.Ordinal)..];
        command.ShouldContain("[Entity(nameof(SendBasket.BasketId))] CheckedOutBasket? checkedOutBasket");
    }

    [Fact]
    public void an_unkeyed_read_stays_on_the_triggers_handler_as_the_automations_todo_list()
    {
        var model = declared(baskets);
        var scaffolded = SliceScaffolder.Plan(model, new SliceScaffoldOptions { RootNamespace = "Clinic", ResolveType = resolve });

        var code = scaffolded.Files.Single(x => x.Code.Contains("class ArticleRepricedHandler")).Code;
        code.ShouldContain("// TODO: read the BasketsWithArticles");

        var command = scaffolded.Files.Single(x => x.Code.Contains("class RetireItemHandler")).Code;
        command[command.IndexOf("class RetireItemHandler", StringComparison.Ordinal)..].ShouldNotContain("BasketsWithArticles");
    }

    // ---------------------------------------------------------------- 4. the examples' values

    [Fact]
    public void a_refusal_carries_the_examples_values_on_the_streams_they_name()
    {
        var refusal = method(fileOf(plan(), "PutInBasket.cs"), "the_basket_already_holds_3_items");

        refusal.ShouldContain("var theBasket = Guid.CreateVersion7(); // \"B1\" in the model");
        refusal.ShouldContain("var theArticle = Guid.CreateVersion7(); // \"A1\" in the model");
        refusal.ShouldContain("Specify<ArticleStocked>().With(x => x.ArticleId, theArticle).With(x => x.Stock, 5)");
        refusal.ShouldContain("Specify<BasketCreated>().With(x => x.BasketId, theBasket)");
        refusal.ShouldContain(".With(x => x.ItemId, theItem3)");

        // Every item is on the basket's stream, which the example names on BasketCreated: no stream is keyed by an item
        refusal.ShouldNotContain("GivenEventsOn<Basket>(theItem");
        refusal.ShouldNotContain("GivenEvents<Basket>(theItem");

        // The act addresses the same basket and article
        refusal.ShouldContain("await WhenReceived(Specify<PutInBasket>()");
        refusal.ShouldContain(".With(x => x.BasketId, theBasket)");
        refusal.ShouldContain(".With(x => x.ArticleId, theArticle)");
    }

    [Fact]
    public void the_success_specifications_are_arranged_from_the_examples_of_a_success()
    {
        var code = fileOf(plan(), "PutInBasket.cs");

        // Starting the basket: only the article's stock arranged, and the act's values
        var start = method(code, "put_in_basket");
        start.ShouldContain("Specify<ArticleStocked>().With(x => x.ArticleId, theArticle).With(x => x.Stock, 5)");
        start.ShouldContain("| Price | 10 |");
        start.ShouldContain("await GivenNoEventsFor<Basket>(theBasket);");

        // Onto a basket that exists: the example that arranges the basket
        var appending = method(code, "put_in_basket_to_an_existing_basket");
        appending.ShouldContain("await GivenEvents<Basket>(theBasket,");
        appending.ShouldContain("| Price | 12.5 |");
        appending.ShouldNotContain("TODO: the events the Basket stream already has");
    }

    [Fact]
    public void an_example_that_arranges_nothing_arranges_nothing_and_says_no_todo()
    {
        var refusal = method(fileOf(plan(), "PutInBasket.cs"), "the_article_is_out_of_stock");

        // The first example of the refusal: an article nobody stocked
        refusal.ShouldNotContain("Given");
        refusal.ShouldNotContain("TODO: the events that make this refusal true");
        refusal.ShouldContain(".With(x => x.ArticleId, theArticle)");
    }

    [Fact]
    public void a_value_the_applications_type_cannot_take_is_left_out()
    {
        var model = declared(m =>
        {
            m.Command<CheckOutBasket>().InChapter("Baskets").TriggeredBy(TriggerKind.MessageHandler)
                .Against<Basket>().Emits<BasketCheckedOut>()
                .Refuses(CheckedOut)
                .LinksToSpecification("CheckOutBasket/twice is refused", example(
                    [given<BasketCheckedOut>(("BasketId", "B1"), ("NoSuchMember", "x"))],
                    when<CheckOutBasket>(("BasketId", "B1"), ("Price", "not a number")),
                    refused(CheckedOut)));
        });

        var code = fileOf(PendingSpecScaffolder.Plan(request(model, output, store: null)), "CheckOutBasket.cs");
        code.ShouldNotContain("NoSuchMember");
        code.ShouldNotContain("Price");
        code.ShouldContain(".With(x => x.BasketId, theBasket)");
    }

#if NET10_0
    [Fact]
    public void the_specifications_compile_against_the_application()
    {
        // In memory, as PendingSpecCompilationTests compiles them: the spec files, the application files the scaffold
        // planned, and this assembly's types, which are the application's
        var request = PendingSpecScaffolderTests.request(declared(baskets), output, store: null);
        var result = PendingSpecScaffolder.Plan(request);
        result.Skipped.ShouldBeEmpty();

        var sources = result.Files.Select(x => (Path: x.Path, Content: x.Content))
            .Concat(request.Plan.Files.Where(x => x.AppendClass is null && x.InsertInto is null).Select(x => (Path: "App/" + x.RelativePath, Content: x.Code)))
            .Append((Path: "App/Program.cs", Content: "public class Program;\n"))
            .ToList();

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Basket).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(x => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(x));

        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Clinic.Specs",
            sources.Select(x => Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(x.Content,
                new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview), x.Path)),
            references,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: Microsoft.CodeAnalysis.NullableContextOptions.Enable));

        using var assembly = new MemoryStream();
        var errors = compilation.Emit(assembly).Diagnostics
            .Where(x => x.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)
            .Select(x => x.ToString())
            .ToList();
        errors.ShouldBeEmpty(string.Join("\n", errors) + "\n\n" + string.Join("\n\n", result.Files.Skip(2).Select(x => x.Content)));
    }
#endif
}
