using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using Wolverine.Configuration.EventModeling.Scaffolding;
using static Wolverine.Bobcat.EventModel.Tests.PendingSpecScaffolderTests;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// Two findings of the Wolverine 7.2 release rehearsal (ShoppingCart from scratch) in what <c>scaffold --pending-specs</c>
/// writes. F11: the test host's comment on <c>DisableAllExternalWolverineTransports()</c> was left out when the application
/// configured a broker but had no listener on it yet -- the translations' listeners are wired after the scaffold, as their
/// notice says -- so it now names the external systems the model declares. F12: a translation that starts its stream was
/// given another slice's events as its history (the inventory report arranged the pricing report's event) and asserted
/// <c>ThenEvents(typeof(...))</c>; it now arranges nothing and reads the stream it started, as a command does.
/// </summary>
public class PendingSpecRehearsalFixesTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wolverine-pending-rehearsal-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string output => Path.Combine(_root, "Clinic");

    private static string fileOf(PendingSpecPlan plan, string file)
        => plan.Files.Single(x => x.Path.EndsWith(file, StringComparison.Ordinal)).Content;

    // The product's stream records what the stock system and the pricing system report; either report can come first
    private static void productReports(EventModelBuilder m)
    {
        m.Translation("StockReport").InChapter("Products").Command<ExternalStockReported>()
            .TriggeredBy("The stock system reports", TriggerKind.External)
            .ExternalSystem("Stock system", ExternalSystemDirection.Inbound)
            .StartsStream<StockedProduct>().Emits<StockCounted>();

        m.Translation("PriceReport").InChapter("Products").Command<ExternalPriceReported>()
            .TriggeredBy("The pricing system reports", TriggerKind.External)
            .ExternalSystem("Pricing system", ExternalSystemDirection.Inbound)
            .StartsStream<StockedProduct>().Emits<PriceSet>();
    }

    // ---------------------------------------------------------------- F12

    [Fact]
    public void a_translation_that_starts_its_stream_arranges_nothing_and_reads_the_stream_it_started()
    {
        var code = fileOf(PendingSpecScaffolder.Plan(request(declared(productReports), output)), "StockReport.cs");

        code.ShouldNotContain("GivenEvents");
        code.ShouldNotContain("PriceSet");
        code.ShouldContain("await WhenPublished(Specify<ExternalStockReported>());");
        code.ShouldContain("await ThenStreamIsStartedWithEvents<StockedProduct>(Specify<StockCounted>());");
        code.ShouldNotContain("ThenEvents(typeof(StockCounted))");
    }

    [Fact]
    public void a_translation_against_a_stream_another_slice_starts_still_arranges_that_start()
    {
        var code = fileOf(PendingSpecScaffolder.Plan(request(declared(m =>
        {
            m.Command<OpenStockedProduct>().InChapter("Products").TriggeredBy(TriggerKind.MessageHandler)
                .StartsStream<StockedProduct>().Emits<StockedProductOpened>();
            m.Translation("StockReport").InChapter("Products").Command<ExternalStockReported>()
                .TriggeredBy("The stock system reports", TriggerKind.External)
                .Against<StockedProduct>().Emits<StockCounted>();
        }), output)), "StockReport.cs");

        code.ShouldContain("Specify<StockedProductOpened>()");
    }

    // ---------------------------------------------------------------- F11

    [Fact]
    public void the_test_host_names_the_external_systems_when_no_transport_is_in_use_yet()
    {
        var model = declared(m =>
        {
            productReports(m);
            m.Command<PublishStockedProduct>().InChapter("Products").TriggeredBy(TriggerKind.MessageHandler)
                .Against<StockedProduct>().Emits<StockedProductPublished>()
                .ExternalSystem("Order system", ExternalSystemDirection.Outbound);
        });

        var support = fileOf(PendingSpecScaffolder.Plan(request(model, output)), "TestSupport.cs");
        support.ShouldContain("// The application talks to Stock system and Pricing system and Order system through a transport; this stubs every");
        support.ShouldContain("services.DisableAllExternalWolverineTransports();");

        var result = new PendingSpecScaffolder().Scaffold(request(model, output, dryRun: true));
        result.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.SpecProjectCheck &&
                                          x.Message.Contains("the application talks to Stock system and Pricing system and Order system through a transport"));
    }

    [Fact]
    public void a_transport_in_use_is_named_rather_than_the_systems()
    {
        var model = declared(productReports);
        var basis = request(model, output);
        var withTransport = new PendingSpecRequest
        {
            Model = model, Plan = basis.Plan, RootNamespace = basis.RootNamespace, OutputDirectory = basis.OutputDirectory,
            ResolveType = basis.ResolveType, WolverineHttp = basis.WolverineHttp, Store = basis.Store,
            ExternalTransports = ["Kafka"]
        };
        var support = fileOf(PendingSpecScaffolder.Plan(withTransport), "TestSupport.cs");

        support.ShouldContain("// The application listens to or publishes on Kafka; this stubs them out, so the");
        support.ShouldNotContain("talks to Stock system");
    }

    [Fact]
    public void no_external_system_and_no_transport_no_comment()
    {
        var support = fileOf(PendingSpecScaffolder.Plan(request(declared(scheduling), output)), "TestSupport.cs");

        support.ShouldNotContain("through a transport");
        support.ShouldNotContain("listens to or publishes on");
        support.ShouldContain("services.DisableAllExternalWolverineTransports();");
    }
}
