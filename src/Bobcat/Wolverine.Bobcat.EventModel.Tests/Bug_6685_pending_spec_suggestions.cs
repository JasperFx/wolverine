#if NET10_0
using System.Reflection;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using Wolverine.Configuration.EventModeling.Scaffolding;
using static Wolverine.Bobcat.EventModel.Tests.PendingSpecScaffolderTests;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6685, from Jeremy's review of the 7.2 rehearsal's ShoppingCart specifications (round 2): what
/// <c>scaffold --pending-specs</c> suggests beyond one specification per slice --
/// <list type="number">
/// <item>a pending specification of the sending failure rules of an endpoint a slice publishes to;</item>
/// <item>a pending raw-JSON contract test per translation whose listener reads raw JSON;</item>
/// <item>one shared Given vocabulary per aggregate, written once and extended on re-runs, which <c>write-specs</c> uses too.</item>
/// </list>
/// </summary>
public class Bug_6685_pending_spec_suggestions : IDisposable
{
    private const string Reminders = "tcp://localhost:2685/";
    private const string Stock = "tcp://localhost:2686/";

    private const string RetryThenDiscard =
        "Exception is System.Exception: send attempt 1: Retry inline with a delay of 00:00:00.1000000; after that: move to error queue";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wolverine-6685-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string output => Path.Combine(_root, "Clinic");
    private string specs => Path.Combine(_root, "Clinic.Specs");

    private static void cancellations(EventModelBuilder m)
    {
        scheduling(m);

        // Publishes the reminder to an endpoint with a sending failure rule
        m.Slice("CancelAppointment").InChapter("Scheduling").TriggeredBy(TriggerKind.MessageHandler)
            .Command<CancelAppointment>().Against<Appointment>().Emits<AppointmentCancelled>().Publishes<SendReminder>();
    }

    private static void baskets(EventModelBuilder m)
    {
        m.Command<PutInBasket>().InChapter("Baskets").TriggeredBy(TriggerKind.MessageHandler)
            .StartsStream<Basket>().Emits<BasketCreated>().Emits<ItemPutInBasket>();

        m.Command<CheckOutBasket>().InChapter("Baskets").TriggeredBy(TriggerKind.MessageHandler)
            .Against<Basket>().Emits<BasketCheckedOut>();
    }

    private static void stockReports(EventModelBuilder m, bool withExample = true)
    {
        var report = m.Translation("StockReport").InChapter("Products").Command<ExternalStockReported>()
            .TriggeredBy("The stock system reports", TriggerKind.External)
            .ExternalSystem("Stock system", ExternalSystemDirection.Inbound)
            .StartsStream<StockedProduct>().Emits<StockCounted>();

        if (withExample)
        {
            report.LinksToSpecification("StockReport/the stock system reports a product", new SpecificationBody
            {
                Act = SpecificationActDescriptor.MessageReceived(nameof(ExternalStockReported),
                    new Dictionary<string, string> { ["stockedProductId"] = "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69", ["quantity"] = "5" }),
                Outcomes = [SpecificationOutcomeDescriptor.EventEmitted(nameof(StockCounted), new Dictionary<string, string>())]
            });
        }
    }

    private PendingSpecRequest requestFor(Action<EventModelBuilder> configure, IReadOnlyList<SendingFailureRoute>? routes = null,
        IReadOnlyList<RawJsonListener>? listeners = null, bool dryRun = true)
    {
        var basis = request(declared(configure), output, dryRun: dryRun);
        return new PendingSpecRequest
        {
            Model = basis.Model,
            Plan = basis.Plan,
            RootNamespace = basis.RootNamespace,
            OutputDirectory = basis.OutputDirectory,
            ResolveType = basis.ResolveType,
            WolverineHttp = basis.WolverineHttp,
            Store = basis.Store,
            DryRun = dryRun,
            SendingFailureRoutes = routes ?? [],
            RawJsonListeners = listeners ?? []
        };
    }

    private static SendingFailureRoute reminderRoute(bool own = true, int? attempts = 2)
        => new(typeof(SendReminder).FullName!, new Uri(Reminders), "reminders", own, [RetryThenDiscard]) { SendAttempts = attempts };

    // A Kafka topic reads a raw payload as its listener would; the TCP transport cannot yet
    private const string KafkaStock = "kafka://topic/stock";

    private static RawJsonListener stockListener(bool supported = true)
        => new(typeof(ExternalStockReported).FullName!, new Uri(supported ? KafkaStock : Stock), "Stock system")
        {
            SupportsRawMessageReading = supported
        };

    private static string fileOf(PendingSpecPlan plan, string path) => plan.Files.Single(x => x.Path == path).Content;

    // ---------------------------------------------------------------- 3. one Given vocabulary per aggregate

    [Fact]
    public void every_given_on_an_aggregates_stream_comes_from_its_given_class()
    {
        var plan = PendingSpecScaffolder.Plan(requestFor(baskets));

        fileOf(plan, "Baskets/CheckOutBasket.cs").ShouldContain(
            """
                    await GivenEvents<Basket>(theBasket,
                        Created(theBasket),
                        PutItemInBasket(theBasket));
            """);
        plan.Files.Where(x => !x.Path.StartsWith("Givens/", StringComparison.Ordinal))
            .ShouldAllBe(x => !System.Text.RegularExpressions.Regex.IsMatch(x.Content, @"Given(Events|EventsOn|Context)<\w+>\(\w+,\s*Specify<"));

        // One factory per event the model stores on the stream, keyed by the member holding the stream's id
        fileOf(plan, "Givens/BasketEvents.cs").ShouldBe(
            """
            namespace Clinic.Specs.Givens;

            /// <summary>
            /// The shared Given vocabulary of the Basket stream: one partial event per event it holds, which a
            /// specification extends with .With(...). The GivenEvents call stays in the specification, so the Event Model sees it there
            /// </summary>
            public static class BasketEvents
            {
                public static Specified<BasketCreated> Created(Guid basket)
                    => Specifications.Specify<BasketCreated>().With(x => x.BasketId, basket);

                public static Specified<ItemPutInBasket> PutItemInBasket(Guid basket)
                    => Specifications.Specify<ItemPutInBasket>().With(x => x.BasketId, basket);

                public static Specified<BasketCheckedOut> CheckedOut(Guid basket)
                    => Specifications.Specify<BasketCheckedOut>().With(x => x.BasketId, basket);
            }

            """);

        fileOf(plan, EmlangSpecWriter.GlobalUsingsFile).ShouldEndWith("global using static Clinic.Specs.Givens.BasketEvents;\n");
    }

    [Fact]
    public void an_event_with_no_member_holding_the_stream_id_gets_a_factory_that_takes_nothing()
    {
        // AppointmentBooked carries no AppointmentId
        var plan = PendingSpecScaffolder.Plan(requestFor(scheduling));

        fileOf(plan, "Scheduling/ConfirmAppointment.cs").ShouldContain("await GivenEvents<Appointment>(theAppointment, Booked());");
        fileOf(plan, "Givens/AppointmentEvents.cs")
            .ShouldContain("public static Specified<AppointmentBooked> Booked() => Specifications.Specify<AppointmentBooked>();");
    }

    [Theory]
    [InlineData("Box", "BoxOpened", "Opened")]
    [InlineData("Cart", "CartPublicationFailed", "PublicationFailed")]
    [InlineData("Box", "MealPacked", "PackedMeal")]
    [InlineData("Cart", "OrderLineAdded", "AddedOrderLine")]
    [InlineData("Basket", "ItemPutInBasket", "PutItemInBasket")]
    [InlineData("Box", "Shipped", "Shipped")]
    [InlineData("Box", "LabelPrintout", "LabelPrintoutEvent")]
    public void a_factory_is_named_for_its_event_without_taking_the_events_own_name(string aggregate, string @event, string expected)
    {
        GivenVocabulary.Name(aggregate, @event).ShouldBe(expected);
    }

    [Fact]
    public void a_name_already_taken_gets_the_aggregates_name_after_it()
    {
        var givens = GivenVocabulary.Empty(["CartCreated", "ProductCreated", "Shipped"]);

        givens.For("Cart", "CartCreated", null).Name.ShouldBe("Created");

        // Two Created(Guid) beside each other through using static would be an ambiguous call
        givens.For("Product", "ProductCreated", null).Name.ShouldBe("CreatedProduct");

        // The event's own name is its type's
        givens.For("Box", "Shipped", null).Name.ShouldBe("ShippedBox");

        // A step of the specification vocabulary stays one with the aggregate's name after it, so it goes first
        givens.For("Box", "BoxThenSealed", null).Name.ShouldBe("BoxThenSealed");
        GivenVocabulary.ReservedPrefix("ThenSealedBox").ShouldBeTrue();
        givens.For("Box", "BoxThenShipped", null).Name.ShouldBe("BoxThenShipped");
    }

    [Fact]
    public void no_factory_takes_the_name_of_a_member_of_the_specification_base_classes()
    {
        var members = typeof(Wolverine.Bobcat.Http.WolverineHttpSpec)
            .GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .Where(x => x is not ConstructorInfo && !x.Name.Contains('.') && !x.Name.Contains('<') && !x.Name.StartsWith("get_") &&
                        !x.Name.StartsWith("set_") && !x.Name.StartsWith("add_") && !x.Name.StartsWith("remove_"))
            .Where(x => x switch
            {
                MethodBase method => method.IsPublic || method.IsFamily || method.IsFamilyOrAssembly,
                PropertyInfo property => property.GetMethod is { } get && (get.IsPublic || get.IsFamily || get.IsFamilyOrAssembly),
                FieldInfo field => field.IsPublic || field.IsFamily || field.IsFamilyOrAssembly,
                EventInfo => true,
                _ => false
            })
            .Select(x => x.Name)
            .Distinct()
            .ToList();

        members.ShouldNotBeEmpty();
        members.Where(x => !GivenVocabulary.IsReserved(x)).ShouldBeEmpty();
    }

    [Fact]
    public void a_rerun_arranges_through_the_factories_the_spec_project_already_has_and_adds_only_the_missing_ones()
    {
        // The developer renamed Created to Opened and gave it a second parameter with a default
        var givens = Path.Combine(specs, "Givens", "BasketEvents.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(givens)!);
        File.WriteAllText(givens,
            """
            namespace Clinic.Specs.Givens;

            public static class BasketEvents
            {
                public static Specified<BasketCreated> Opened(Guid basket, string? note = null)
                    => Specifications.Specify<BasketCreated>().With(x => x.BasketId, basket);
            }

            """);

        var result = new PendingSpecScaffolder().Scaffold(requestFor(baskets, dryRun: false));

        File.ReadAllText(Path.Combine(specs, "Baskets", "CheckOutBasket.cs")).ShouldContain("Opened(theBasket),");

        var extended = File.ReadAllText(givens);
        extended.ShouldContain("public static Specified<BasketCreated> Opened(Guid basket, string? note = null)");
        extended.ShouldNotContain("Created(Guid basket)");
        extended.ShouldContain("public static Specified<ItemPutInBasket> PutItemInBasket(Guid basket)");
        extended.ShouldContain("public static Specified<BasketCheckedOut> CheckedOut(Guid basket)");

        result.Files.ShouldContain(x => x.RelativePath == "../Clinic.Specs/Givens/BasketEvents.cs" && x.Mode == "merge");
        result.Notices.ShouldContain(x => x.Code == ScaffoldNoticeCodes.SpecProjectFile &&
                                          x.Message.Contains("BasketEvents.PutItemInBasket", StringComparison.Ordinal));
    }

    [Fact]
    public void write_specs_arranges_through_the_same_vocabulary()
    {
        var board = global::Bobcat.EventModel.Emlang.EventModelersJsonReader.Read(Boards.OrdersSpec);
        var specs = EmlangSpecWriter.Write(board, global::Bobcat.EventModel.Emlang.EmlangImport.ToCurated(board, "Orders", "Orders").Model,
            "Orders", "Orders.Specs", "marten");

        var givens = specs.Files.Where(x => x.Path.StartsWith("Givens/", StringComparison.Ordinal)).ToList();
        givens.ShouldNotBeEmpty();

        var usings = specs.Files.Single(x => x.Path == EmlangSpecWriter.GlobalUsingsFile).Content;
        foreach (var given in givens)
        {
            usings.ShouldContain($"global using static Orders.Specs.Givens.{Path.GetFileNameWithoutExtension(given.Path)};");
        }

        // No specification repeats a given's partial: each comes from a factory
        specs.Files.Where(x => !x.Path.StartsWith("Givens/", StringComparison.Ordinal))
            .ShouldAllBe(x => !System.Text.RegularExpressions.Regex.IsMatch(x.Content, @"Given(Events|EventsOn|Context)<\w+>\(\w+, Specify<"));
    }

    [Fact]
    public void global_usings_merge_keeps_a_using_static_static()
    {
        var merged = SpecMerge.MergeGlobalUsings("global using Xunit;\n",
            "global using Xunit;\nglobal using static Clinic.Specs.Givens.BasketEvents;\n", "GlobalUsings.cs");

        merged.Content.ShouldBe("global using Xunit;\nglobal using static Clinic.Specs.Givens.BasketEvents;\n");
    }

    // ---------------------------------------------------------------- 1. a sending failure specification

    [Fact]
    public void a_slice_publishing_to_an_endpoint_with_sending_failure_rules_gets_a_delivery_failure_specification()
    {
        var plan = PendingSpecScaffolder.Plan(requestFor(cancellations, routes: [reminderRoute()]));

        fileOf(plan, "Scheduling/CancelAppointmentDeliveryFailure.cs").ShouldBe(
            """
            namespace Clinic.Specs.Scheduling;

            // Every send to tcp://localhost:2685/ fails in these specifications (SimulateSendFailures), so the endpoint's
            // sending failure rules decide what becomes of SendReminder:
            //   Exception is System.Exception:
            //     send attempt 1: Retry inline with a delay of 00:00:00.1000000
            //     after that: move to error queue
            [BobcatFeature("CancelAppointment delivery failure")]
            [BobcatSlice(SliceType = typeof(CancelAppointment))]
            public class cancel_appointment_delivery_failure_specs(AppFixture app) : ClinicSpec(app), IAsyncLifetime
            {
                private static readonly Uri Reminders = new("tcp://localhost:2685/");

                async ValueTask IAsyncLifetime.InitializeAsync()
                {
                    await ResetAsync();
                    Host.SimulateSendFailures(Reminders);
                }

                ValueTask IAsyncDisposable.DisposeAsync()
                {
                    Host.RestoreSends(Reminders);
                    return ValueTask.CompletedTask;
                }

                [BobcatSpec(Pending = true)]
                public async Task send_reminder_cannot_be_delivered()
                {
                    // TODO: assert what the rules cause once delivery fails -- the events or messages they record, or nothing at all

                    var theAppointment = Guid.CreateVersion7();

                    await GivenEvents<Appointment>(theAppointment, Booked());

                    await WhenReceived(Specify<CancelAppointment>());

                    ThenEvents(typeof(AppointmentCancelled));

                    await ThenSendAttempts(Reminders, 2);
                    await ThenNoOutgoingEnvelopesFor(Reminders);
                }
            }

            """);

        var spec = plan.Specs.Single(x => x.Spec.SendsFailTo is not null).Spec;
        spec.Identity.ShouldBe("CancelAppointment delivery failure/send reminder cannot be delivered");
        spec.SendingFailureRules.ShouldBe([RetryThenDiscard]);

        fileOf(plan, EmlangSpecWriter.GlobalUsingsFile).ShouldContain("global using Wolverine.Tracking;\n");
    }

    [Fact]
    public void rules_that_never_give_up_leave_the_send_attempts_to_the_developer()
    {
        var plan = PendingSpecScaffolder.Plan(requestFor(cancellations, routes: [reminderRoute(attempts: null)]));

        var code = fileOf(plan, "Scheduling/CancelAppointmentDeliveryFailure.cs");
        code.ShouldNotContain("await ThenSendAttempts(");
        code.ShouldNotContain("await ThenNoOutgoingEnvelopesFor(");
        code.ShouldContain("// endpoint's circuit breaker decides: assert what you expect with ThenSendAttempts(Reminders, ...)");
    }

    [Fact]
    public void the_report_names_the_rule_and_the_api()
    {
        var result = new PendingSpecScaffolder().Scaffold(requestFor(cancellations, routes: [reminderRoute()]));

        var notice = result.Notices.Single(x => x.Message.Contains("cannot be delivered", StringComparison.Ordinal));
        notice.Code.ShouldBe(ScaffoldNoticeCodes.PendingSpec);
        notice.Path.ShouldBe("../Clinic.Specs/Scheduling/CancelAppointmentDeliveryFailure.cs");
        notice.Message.ShouldContain("every send to tcp://localhost:2685/ fails (SimulateSendFailures in InitializeAsync, RestoreSends in DisposeAsync)");
        notice.Message.ShouldContain(RetryThenDiscard);
        notice.Message.ShouldContain("the durable outbox stays the application's choice");

        // No validation tests beside it: those are the slice's own
        result.Files.ShouldNotContain(x => x.RelativePath.Contains("DeliveryFailureValidationTests", StringComparison.Ordinal));
    }

    [Fact]
    public void no_sending_failure_rule_no_delivery_failure_specification()
    {
        var plan = PendingSpecScaffolder.Plan(requestFor(cancellations));

        plan.Files.ShouldNotContain(x => x.Path.Contains("DeliveryFailure", StringComparison.Ordinal));
        plan.Specs.ShouldNotContain(x => x.Spec.SendsFailTo != null);
        fileOf(plan, EmlangSpecWriter.GlobalUsingsFile).ShouldNotContain("Wolverine.Tracking");
    }

    [Fact]
    public void nothing_written_turns_on_the_durable_outbox()
    {
        var plan = PendingSpecScaffolder.Plan(requestFor(m =>
        {
            cancellations(m);
            stockReports(m);
        }, routes: [reminderRoute(own: false)], listeners: [stockListener()]));

        plan.Files.ShouldAllBe(x => !x.Content.Contains("Durable", StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- 2. a raw-JSON contract test per translation

    [Fact]
    public void a_translation_read_as_raw_json_gets_a_contract_test_with_the_models_example_values()
    {
        var plan = PendingSpecScaffolder.Plan(requestFor(m => stockReports(m), listeners: [stockListener()]));

        var contracts = fileOf(plan, PendingSpecScaffolder.ContractsFile);
        contracts.ShouldContain(
            """
                [Fact(Skip = "Pending: check the sample is what the Stock system sends, then remove Skip")]
                public async Task the_stock_system_sends_external_stock_reported()
                {
                    const string sent = \"\"\"
                        {
                          "stockedProductId": "0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69",
                          "quantity": 5
                        }
                        \"\"\";

                    var received = await Listener("kafka://topic/stock").ReadRawMessageAsync<ExternalStockReported>(sent);

                    Assert.Equal(Guid.Parse("0b8d2f3e-6a51-4c8e-9a47-1f2d3c4b5a69"), received.StockedProductId);
                    Assert.Equal(5, received.Quantity);
                }
            """.Replace("\\\"", "\""));
        contracts.ShouldContain("[Collection(\"Clinic\")]");
        contracts.ShouldContain("private Endpoint Listener(string uri)");
        contracts.ShouldNotContain("ReadWithTheEndpointsSerializer");

        var contract = plan.Contracts.ShouldHaveSingleItem();
        contract.Slice.ShouldBe("StockReport");
        contract.Method.ShouldBe("the_stock_system_sends_external_stock_reported");
        contract.Listener.ShouldBe(KafkaStock);
        contract.Message.ShouldBe(nameof(ExternalStockReported));
        contract.Unvalued.ShouldBeEmpty();
        contract.ReadsAsTheListener.ShouldBeTrue();
    }

    [Fact]
    public void a_transport_that_cannot_read_raw_payloads_yet_keeps_its_contract_test_with_a_todo()
    {
        var plan = PendingSpecScaffolder.Plan(requestFor(m => stockReports(m), listeners: [stockListener(supported: false)]));

        var contracts = fileOf(plan, PendingSpecScaffolder.ContractsFile);
        contracts.ShouldContain("public void the_stock_system_sends_external_stock_reported()");
        contracts.ShouldContain("// TODO: tcp endpoints cannot read a raw payload as their listener would yet (ReadRawMessageAsync reads");
        contracts.ShouldContain("var received = Assert.IsType<ExternalStockReported>(ReadWithTheEndpointsSerializer(\"tcp://localhost:2686/\", sent));");
        contracts.ShouldContain("var serializer = endpoint.DefaultSerializer ?? runtime.Options.DetermineSerializer(envelope);");
    }

    [Fact]
    public void a_member_the_examples_give_no_value_is_a_todo()
    {
        var plan = PendingSpecScaffolder.Plan(requestFor(m => stockReports(m, withExample: false), listeners: [stockListener()]));

        var contracts = fileOf(plan, PendingSpecScaffolder.ContractsFile);
        contracts.ShouldContain("// TODO: what the Stock system sends for StockedProductId, Quantity; the model's examples give no value");
        contracts.ShouldContain("\"stockedProductId\": \"00000000-0000-0000-0000-000000000000\",");
        contracts.ShouldContain("\"quantity\": 0");
        contracts.ShouldContain("// TODO: assert the ExternalStockReported the sample becomes");
        plan.Contracts.Single().Unvalued.ShouldBe(["StockedProductId", "Quantity"]);
    }

    [Fact]
    public void a_translation_whose_listener_reads_wolverine_envelopes_gets_no_contract_test()
    {
        var plan = PendingSpecScaffolder.Plan(requestFor(m => stockReports(m)));

        plan.Files.ShouldNotContain(x => x.Path == PendingSpecScaffolder.ContractsFile);
        plan.Contracts.ShouldBeEmpty();
    }

    [Fact]
    public void a_rerun_adds_a_new_translations_contract_test_to_the_file()
    {
        var path = Path.Combine(specs, "Contracts", "RawJsonContracts.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path,
            """
            using Wolverine.Configuration;

            namespace Clinic.Specs.Contracts;

            [Collection("Clinic")]
            public class raw_json_contracts(AppFixture app)
            {
                [Fact]
                public void the_pricing_system_sends_a_price()
                {
                }

                private Endpoint Listener(string uri) => throw new NotImplementedException();
            }

            """);

        var result = new PendingSpecScaffolder().Scaffold(requestFor(m => stockReports(m), listeners: [stockListener()], dryRun: false));

        var merged = File.ReadAllText(path);
        merged.ShouldContain("public void the_pricing_system_sends_a_price()");
        merged.ShouldContain("public async Task the_stock_system_sends_external_stock_reported()");
        merged.ShouldContain("private Endpoint Listener(string uri) => throw new NotImplementedException();");
        merged.Split("Endpoint Listener(string").Length.ShouldBe(2);

        result.Notices.ShouldContain(x => x.Message.StartsWith("pending raw-JSON contract test the_stock_system_sends_external_stock_reported",
            StringComparison.Ordinal));
    }

    // ---------------------------------------------------------------- all three compile

    [Fact]
    public void the_delivery_failure_specification_the_contract_tests_and_the_given_classes_compile()
    {
        var request = requestFor(m =>
        {
            cancellations(m);
            baskets(m);
            stockReports(m);
        }, routes: [reminderRoute()], listeners: [stockListener()]);
        var plan = PendingSpecScaffolder.Plan(request);

        plan.Files.ShouldContain(x => x.Path == "Scheduling/CancelAppointmentDeliveryFailure.cs");
        plan.Files.ShouldContain(x => x.Path == PendingSpecScaffolder.ContractsFile);
        plan.Files.ShouldContain(x => x.Path == "Givens/BasketEvents.cs");

        var sources = plan.Files.Select(x => (Path: x.Path, Content: x.Content))
            .Concat(request.Plan.Files.Where(x => x.AppendClass is null && x.InsertInto is null).Select(x => (Path: "App/" + x.RelativePath, Content: x.Code)))
            .Append((Path: "App/Program.cs", Content: "public class Program;\n"))
            .ToList();

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(Appointment).Assembly.Location)
            .Concat(AppDomain.CurrentDomain.GetAssemblies().Where(x => !x.IsDynamic && x.Location.Length > 0).Select(x => x.Location))
            .GroupBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase)
            .Select(x => MetadataReference.CreateFromFile(x.First()));

        var compilation = CSharpCompilation.Create("Clinic.Specs6685",
            sources.Select(x => CSharpSyntaxTree.ParseText(x.Content, new CSharpParseOptions(LanguageVersion.Preview), x.Path)),
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

        var errors = compilation.GetDiagnostics().Where(x => x.Severity == DiagnosticSeverity.Error).Select(x => x.ToString()).ToList();
        errors.ShouldBeEmpty(string.Join("\n", errors));
    }
}
#endif
