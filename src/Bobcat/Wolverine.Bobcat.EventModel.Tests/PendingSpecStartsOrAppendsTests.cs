using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using static Wolverine.Bobcat.EventModel.Tests.PendingSpecScaffolderTests;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// The Wolverine 7.2 release rehearsal (F5): a slice declared <c>StartsOrAppendsTo&lt;T&gt;()</c> (JasperFx 3.28) starts its
/// stream when it is missing and appends to it when it exists, so <c>scaffold --pending-specs</c> specifies it both ways:
/// one specification that starts the stream, and one onto a stream that exists, which expects only the events that do not
/// create it.
/// </summary>
public class PendingSpecStartsOrAppendsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wolverine-pending-starts-or-appends-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string output => Path.Combine(_root, "Clinic");

    private static string fileOf(PendingSpecPlan plan, string file)
        => plan.Files.Single(x => x.Path.EndsWith(file, StringComparison.Ordinal)).Content;

    [Fact]
    public void a_command_that_starts_or_appends_is_specified_both_ways()
    {
        var result = PendingSpecScaffolder.Plan(request(declared(m =>
            m.Command<AddToCart>().InChapter("Shopping").TriggeredBy(TriggerKind.MessageHandler)
                .StartsOrAppendsTo<ShoppingCart>().Emits<ShoppingCartCreated>().Emits<AddedToCart>()), output));

        result.Specs.Select(x => x.Spec.Identity).ShouldBe(["AddToCart/add to cart", "AddToCart/add to cart to an existing shopping cart"]);

        var code = fileOf(result, "AddToCart.cs");

        // Starting the stream: nothing arranged, both events on the new stream
        code.ShouldContain("public async Task add_to_cart()");
        code.ShouldContain("await ThenStreamIsStartedWithEvents<ShoppingCart>(");

        // Onto a stream that exists: its history arranged, and only the event that does not create it expected
        code.ShouldContain("public async Task add_to_cart_to_an_existing_shopping_cart()");
        code.ShouldContain("await GivenEvents<ShoppingCart>(");
        code.ShouldContain("ThenEvents(typeof(AddedToCart));");
    }

    [Fact]
    public void a_translation_that_starts_or_appends_is_specified_both_ways()
    {
        var result = PendingSpecScaffolder.Plan(request(declared(m =>
            m.Translation("StockReport").InChapter("Products").Command<ExternalStockReported>()
                .TriggeredBy("The stock system reports", TriggerKind.External)
                .StartsOrAppendsTo<StockedProduct>().Emits<StockCounted>()), output));

        var code = fileOf(result, "StockReport.cs");
        code.ShouldContain("public async Task stock_report()");
        code.ShouldContain("await ThenStreamIsStartedWithEvents<StockedProduct>(Specify<StockCounted>());");
        code.ShouldContain("public async Task stock_report_to_an_existing_stocked_product()");
        code.ShouldContain("ThenEvents(typeof(StockCounted));");
    }

    [Fact]
    public void a_plain_stream_start_is_specified_once()
    {
        var result = PendingSpecScaffolder.Plan(request(declared(m =>
            m.Command<AddToCart>().InChapter("Shopping").TriggeredBy(TriggerKind.MessageHandler)
                .StartsStream<ShoppingCart>().Emits<ShoppingCartCreated>().Emits<AddedToCart>()), output));

        result.Specs.Select(x => x.Spec.Identity).ShouldBe(["AddToCart/add to cart"]);
    }
}
