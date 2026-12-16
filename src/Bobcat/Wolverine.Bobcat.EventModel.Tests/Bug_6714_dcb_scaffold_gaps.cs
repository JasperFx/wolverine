using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using Wolverine.Configuration.EventModeling.Scaffolding;
using static Wolverine.Bobcat.EventModel.Tests.PendingSpecScaffolderTests;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6714, from the Wolverine 7.2 rehearsal's HotelManagement take 2: what <c>scaffold --pending-specs</c> wrote for a DCB
/// model that the developer then fixed by hand --
/// <list type="number">
/// <item>dates and times as <c>Parse</c> calls, which <c>bobcat preview</c> shows as code (A9);</item>
/// <item>an automation's to-do-list examples acting on the command rather than on the event it reacts to (A13);</item>
/// <item>no shared Given vocabulary for a DCB model, whose events are on no aggregate's stream (A13);</item>
/// <item>an <c>AppFixture</c> whose <c>DisposeAsync</c> disposed a host that never started, hiding why (A8).</item>
/// </list>
/// The boundary and <c>[BoundaryAggregate]</c> halves are in CoreTests' <c>event_model_scaffold_dcb_gaps_6714</c>.
/// </summary>
public class Bug_6714_dcb_scaffold_gaps : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "wolverine-6714-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private string output => Path.Combine(_root, "Clinic");

    private static IReadOnlyDictionary<string, string> values(params (string Key, string Value)[] pairs)
        => pairs.ToDictionary(x => x.Key, x => x.Value);

    internal static void suites(EventModelBuilder m)
    {
        m.Command<AddSuite>().InChapter("Suites").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("AddSuiteDecision").ByTag<SuiteNumber>(nameof(AddSuite.SuiteNumber))
            .Emits<SuiteAdded>().TaggedBy<SuiteNumber>();

        m.Command<RegisterLodger>().InChapter("Lodgers").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("RegistrationDecision").ByTag<LodgerEmail>(nameof(RegisterLodger.Email))
            .Emits<LodgerRegistered>().TaggedBy<LodgerEmail>();

        m.Command<CleanSuite>().InChapter("Suites").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("CleanSuiteDecision").ByTag<SuiteNumber>(nameof(CleanSuite.SuiteNumber))
            .Emits<SuiteCleaned>().TaggedBy<SuiteNumber>();

        m.Command<VacateSuite>().InChapter("Stays").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("VacateDecision").ByTag<StayId>(nameof(VacateSuite.StayId))
            .Emits<SuiteVacated>().TaggedBy<StayId>().TaggedBy<SuiteNumber>().TaggedBy<LodgerEmail>();

        // Book Suite reads the suite's history and the lodger's registration; its examples arrange only some of what
        // carries those tags
        m.Command<BookSuite>().InChapter("Bookings").TriggeredBy(TriggerKind.MessageHandler)
            .Decides<BookSuiteDecision>().ByTag<SuiteNumber>(nameof(BookSuite.SuiteNumber)).ByTag<LodgerEmail>(nameof(BookSuite.Email))
            .Emits<SuiteBooked>().TaggedBy<StayId>().TaggedBy<SuiteNumber>()
            .Refuses("Suite is not available for the requested dates")
            .LinksToSpecification("BookSuite/Books a suite", new SpecificationBody
            {
                GivenEvents =
                [
                    new GivenEventDescriptor(nameof(SuiteAdded)) { Values = values(("SuiteType", "Double")) },
                    new GivenEventDescriptor(nameof(LodgerRegistered)) { Values = values(("Name", "Ada")) }
                ],
                Act = SpecificationActDescriptor.MessageReceived(nameof(BookSuite), values(("CheckIn", "2026-08-10"), ("CheckOut", "2026-08-12"))),
                Outcomes = [SpecificationOutcomeDescriptor.EventEmitted(nameof(SuiteBooked), values(("CheckIn", "2026-08-10"), ("CheckOut", "2026-08-12")))]
            })
            .LinksToSpecification("BookSuite/Rejects a booking over a stay that was not vacated", new SpecificationBody
            {
                GivenEvents =
                [
                    new GivenEventDescriptor(nameof(SuiteAdded)),
                    new GivenEventDescriptor(nameof(LodgerRegistered)),
                    new GivenEventDescriptor(nameof(SuiteBooked)) { Values = values(("CheckIn", "2026-08-10"), ("CheckOut", "2026-08-14")) },
                    new GivenEventDescriptor(nameof(SuiteVacated)) { Values = values(("VacatedAt", "2026-08-11T09:30:00Z")) }
                ],
                Act = SpecificationActDescriptor.MessageReceived(nameof(BookSuite), values(("CheckIn", "2026-08-12"), ("CheckOut", "2026-08-16"))),
                Outcomes = [SpecificationOutcomeDescriptor.Refusal("Suite is not available for the requested dates")]
            });

        // The maintainer rolls every suite behind the window: to-do-list examples on the event it reacts to, and the
        // command's own example
        m.Automation("SuiteMaintainer").InChapter("Suites")
            .On<SuiteWindowOpened>()
            .Reads<SuiteHorizon>()
            .Command<RollSuite>()
            .Decides<RollSuiteDecision>().ByTag<SuiteNumber>(nameof(RollSuite.SuiteNumber))
            .Emits<SuiteRolled>().TaggedBy<SuiteNumber>()
            .LinksToSpecification("RollSuite/Rolls a suite that has never been seeded", new SpecificationBody
            {
                Context = [new ContextReadModelDescriptor(nameof(SuiteHorizon)) { Values = values(("SeededThrough", "2026-10-05")) }],
                Act = SpecificationActDescriptor.MessageReceived(nameof(SuiteWindowOpened), values(("WeekOf", "2026-10-12"))),
                Outcomes = [SpecificationOutcomeDescriptor.MessageCaused(nameof(RollSuite), values(("FromNight", "2026-10-12"), ("ThroughNight", "2027-04-10")), false)]
            })
            .LinksToSpecification("RollSuite/Leaves a suite that is already seeded through the window", new SpecificationBody
            {
                Context = [new ContextReadModelDescriptor(nameof(SuiteHorizon)) { Values = values(("SeededThrough", "2027-04-10")) }],
                Act = SpecificationActDescriptor.MessageReceived(nameof(SuiteWindowOpened), values(("WeekOf", "2026-10-12"))),
                Outcomes = [SpecificationOutcomeDescriptor.NothingEmitted()]
            })
            .LinksToSpecification("RollSuite/Does nothing when the suite is already seeded that far", new SpecificationBody
            {
                GivenEvents =
                [
                    new GivenEventDescriptor(nameof(SuiteAdded)),
                    new GivenEventDescriptor(nameof(SuiteRolled)) { Values = values(("FromNight", "2026-10-12"), ("ThroughNight", "2027-04-10")) }
                ],
                Act = SpecificationActDescriptor.MessageReceived(nameof(RollSuite), values(("FromNight", "2026-10-12"), ("ThroughNight", "2027-04-10"))),
                Outcomes = [SpecificationOutcomeDescriptor.NothingEmitted()]
            });
    }

    private PendingSpecPlan plan() => PendingSpecScaffolder.Plan(request(declared(suites), output, dryRun: true));

    private static string fileOf(PendingSpecPlan plan, string path) => plan.Files.Single(x => x.Path == path).Content;

    // ---------------------------------------------------------------- A9: dates and times as constructors

    [Fact]
    public void example_dates_and_instants_are_written_as_constructors_not_parse_calls()
    {
        var plan = this.plan();
        var all = string.Join("\n", plan.Files.Select(x => x.Content));

        all.ShouldNotContain("DateOnly.Parse");
        all.ShouldNotContain("DateTimeOffset.Parse");
        fileOf(plan, "Bookings/BookSuite.cs").ShouldContain(".With(x => x.CheckIn, new DateOnly(2026, 8, 10))");
        fileOf(plan, "Bookings/BookSuite.cs").ShouldContain(".With(x => x.VacatedAt, new DateTimeOffset(2026, 8, 11, 9, 30, 0, TimeSpan.Zero))");
    }

    [Theory]
    [InlineData("DateOnly", "2026-08-01", "new DateOnly(2026, 8, 1)")]
    [InlineData("DateTimeOffset", "2026-09-12T09:15:00Z", "new DateTimeOffset(2026, 9, 12, 9, 15, 0, TimeSpan.Zero)")]
    [InlineData("DateTimeOffset", "2026-09-12T09:15:00.250+02:00", "new DateTimeOffset(2026, 9, 12, 9, 15, 0, 250, TimeSpan.FromHours(2))")]
    [InlineData("DateTimeOffset", "2026-09-12T09:15:00+05:30", "new DateTimeOffset(2026, 9, 12, 9, 15, 0, new TimeSpan(5, 30, 0))")]
    [InlineData("DateTime", "2026-08-01", "new DateTime(2026, 8, 1)")]
    [InlineData("DateTime", "2026-08-01T10:30:00", "new DateTime(2026, 8, 1, 10, 30, 0)")]
    [InlineData("DateTime", "2026-08-01T10:30:00Z", "new DateTime(2026, 8, 1, 10, 30, 0, DateTimeKind.Utc)")]
    [InlineData("TimeOnly", "11:00", "new TimeOnly(11, 0)")]
    [InlineData("TimeOnly", "11:00:30", "new TimeOnly(11, 0, 30)")]
    public void a_date_or_time_literal_is_a_constructor(string type, string text, string expected)
    {
        EmlangSpecWriter.Literal(type, text).ShouldBe(expected);
    }

    [Fact]
    public void a_value_no_constructor_says_exactly_still_parses()
    {
        // A tenth of a millisecond: no constructor of whole milliseconds states it
        EmlangSpecWriter.Literal("DateTimeOffset", "2026-09-12T09:15:00.0001Z").ShouldBe("DateTimeOffset.Parse(\"2026-09-12T09:15:00.0001Z\")");
    }

    // ---------------------------------------------------------------- A13: an automation's to-do list acts on its trigger

    [Fact]
    public void a_to_do_list_example_acts_on_the_event_the_automation_reacts_to()
    {
        var code = fileOf(plan(), "Suites/SuiteMaintainer.cs");

        code.ShouldContain(
            """
                public async Task rolls_a_suite_that_has_never_been_seeded()
                {
                    await GivenReadModel<SuiteHorizon>(Specify<SuiteHorizon>().With(x => x.SeededThrough, new DateOnly(2026, 10, 5)));

                    await WhenReceived(Specify<SuiteWindowOpened>().With(x => x.WeekOf, new DateOnly(2026, 10, 12)));

                    ThenMessageSent(Specify<RollSuite>()
                        .With(x => x.FromNight, new DateOnly(2026, 10, 12))
                        .With(x => x.ThroughNight, new DateOnly(2027, 4, 10)));
                }
            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void a_to_do_list_example_that_issues_nothing_expects_no_command_sent()
    {
        var code = fileOf(plan(), "Suites/SuiteMaintainer.cs");

        code.ShouldContain(
            """
                public async Task leaves_a_suite_that_is_already_seeded_through_the_window()
                {
                    await GivenReadModel<SuiteHorizon>(Specify<SuiteHorizon>().With(x => x.SeededThrough, new DateOnly(2027, 4, 10)));

                    await WhenReceived(Specify<SuiteWindowOpened>().With(x => x.WeekOf, new DateOnly(2026, 10, 12)));

                    ThenTheActSucceeded();
                    ThenNoMessageSent<RollSuite>();
                }
            """.ReplaceLineEndings("\n"));

        // Never as one of the command's examples that record nothing, acting on the command with none of its values
        code.ShouldNotContain("leaves_a_suite_that_is_already_seeded_through_the_window_2");
        code.Split("WhenReceived(Specify<RollSuite>()").Length.ShouldBe(2);
    }

    [Fact]
    public void the_commands_own_example_still_acts_on_the_command()
    {
        fileOf(plan(), "Suites/SuiteMaintainer.cs").ShouldContain(
            """
                public async Task does_nothing_when_the_suite_is_already_seeded_that_far()
                {
                    var theStream = Guid.CreateVersion7();

                    await GivenEvents(theStream,
                        Added(),
                        Rolled()
                            .With(x => x.FromNight, new DateOnly(2026, 10, 12))
                            .With(x => x.ThroughNight, new DateOnly(2027, 4, 10)));

                    await WhenReceived(Specify<RollSuite>()
            """.ReplaceLineEndings("\n"));
    }

    // ---------------------------------------------------------------- A13: a Given vocabulary per tag type

    [Fact]
    public void a_dcb_model_gets_a_given_vocabulary_per_tag_type()
    {
        var plan = this.plan();

        // Each event in the class of the first tag it carries, what the tag identifies naming the class
        var suite = fileOf(plan, "Givens/SuiteEvents.cs");
        suite.ShouldContain("/// The shared Given vocabulary of the events tagged by SuiteNumber");
        suite.ShouldContain("public static Specified<SuiteAdded> Added() => Specifications.Specify<SuiteAdded>();");
        suite.ShouldContain("public static Specified<SuiteRolled> Rolled() => Specifications.Specify<SuiteRolled>();");

        fileOf(plan, "Givens/LodgerEvents.cs").ShouldContain("public static Specified<LodgerRegistered> Registered()");
        fileOf(plan, "Givens/StayEvents.cs").ShouldContain("public static Specified<SuiteBooked> BookedSuite()");

        fileOf(plan, "GlobalUsings.cs").ShouldContain("global using static Clinic.Specs.Givens.SuiteEvents;");
    }

    [Fact]
    public void a_dcb_specification_arranges_through_the_tag_vocabulary()
    {
        fileOf(plan(), "Bookings/BookSuite.cs").ShouldContain(
            """
                    await GivenEvents(theStream,
                        Added().With(x => x.SuiteType, "Double"),
                        Registered().With(x => x.Name, "Ada"));
            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void the_tag_vocabulary_is_written_with_its_own_notice()
    {
        var result = new PendingSpecScaffolder().Scaffold(new PendingSpecRequest
        {
            Model = declared(suites),
            Plan = request(declared(suites), output).Plan,
            RootNamespace = "Clinic",
            OutputDirectory = output,
            ResolveType = resolve,
            WolverineHttp = true,
            Store = "marten"
        });

        result.Notices.ShouldContain(x => x.Message.StartsWith("the shared Given vocabulary of the events tagged by SuiteNumber,"));
    }

    [Fact]
    public void the_tag_vocabulary_is_named_for_what_the_tag_identifies()
    {
        var none = new HashSet<string>();
        PendingSpecScaffolder.TagVocabularyOf("RoomNumber", none).ShouldBe("Room");
        PendingSpecScaffolder.TagVocabularyOf("GuestEmail", none).ShouldBe("Guest");
        PendingSpecScaffolder.TagVocabularyOf("BookingId", none).ShouldBe("Booking");
        PendingSpecScaffolder.TagVocabularyOf("BookingWeek", none).ShouldBe("BookingWeek");

        // An aggregate's vocabulary has the shorter name already
        PendingSpecScaffolder.TagVocabularyOf("RoomNumber", new HashSet<string> { "Room" }).ShouldBe("RoomNumber");
    }

    // ---------------------------------------------------------------- A8: a host that fails to start says why

    [Fact]
    public void the_fixture_disposes_only_a_host_that_started_and_says_why_one_did_not()
    {
        var support = fileOf(plan(), "TestSupport.cs");

        support.ShouldContain("if (Host is not null) await Host.DisposeAsync();");
        support.ShouldNotContain("public async ValueTask DisposeAsync() => await Host.DisposeAsync();");
        support.ShouldContain("throw new InvalidOperationException($\"The application did not start: {e.GetBaseException().Message}\", e);");
    }

#if NET10_0
    [Fact]
    public void the_specifications_and_the_vocabulary_compile_against_the_application()
    {
        // In memory, as PendingSpecCompilationTests compiles them: the spec files, the application files the scaffold
        // planned, and this assembly's types, which are the application's
        var request = PendingSpecScaffolderTests.request(declared(suites), output, store: null);
        var result = PendingSpecScaffolder.Plan(request);
        result.Skipped.ShouldBeEmpty();

        var sources = result.Files.Select(x => (Path: x.Path, Content: x.Content))
            .Concat(request.Plan.Files.Where(x => x.AppendClass is null && x.InsertInto is null).Select(x => (Path: "App/" + x.RelativePath, Content: x.Code)))
            .Append((Path: "App/Program.cs", Content: "public class Program;\n"))
            .ToList();

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(BookSuite).Assembly.Location)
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
        errors.ShouldBeEmpty(string.Join("\n", errors));
    }
#endif
}
