using JasperFx.Events.EventModeling;
using Shouldly;
using Wolverine.Bobcat.EventModel.Tests.Clinic;
using Wolverine.Configuration.EventModeling.Scaffolding;
using static Wolverine.Bobcat.EventModel.Tests.PendingSpecScaffolderTests;

namespace Wolverine.Bobcat.EventModel.Tests;

/// <summary>
/// GH-6720 (item 1), from the Wolverine 7.2 rehearsal's HotelManagement take 2: the scaffold wrote throwing <c>Apply</c> stubs
/// on view documents beside the multi-stream projection class it also wrote, and the developer then folded the view in that
/// class, leaving five sets of dead stubs. The Apply methods now go on the projection, and the view gets none. This compiles
/// what the scaffold writes against Marten's own <c>MultiStreamProjection</c>, the base a Marten host hands the scaffold.
/// The scaffold's rules are in CoreTests' <c>event_model_view_stubs_6720</c>.
/// </summary>
public class Bug_6720_view_stubs_on_the_projection
{
    private static void views(EventModelBuilder m)
    {
        // A view the model declares multi-stream
        m.View("SuiteLedger").InChapter("Suites").From<SuiteAdded>().From<SuiteCleaned>().AsMultiStream();

        // A view of DCB boundary events, which the scaffold makes multi-stream, offered SingleTagProjection as the base
        m.Command<AddSuite>().InChapter("Suites").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("AddSuiteDecision").ByTag<SuiteNumber>(nameof(AddSuite.SuiteNumber))
            .Emits<SuiteAdded>().TaggedBy<SuiteNumber>();
        m.Command<CleanSuite>().InChapter("Suites").TriggeredBy(TriggerKind.MessageHandler)
            .Decides("CleanSuiteDecision").ByTag<SuiteNumber>(nameof(CleanSuite.SuiteNumber))
            .Emits<SuiteCleaned>().TaggedBy<SuiteNumber>();
        m.View("SuiteRota").InChapter("Suites").From<SuiteAdded>().From<SuiteCleaned>();
    }

    private static ScaffoldPlan plan(ScaffoldDocuments documents) => SliceScaffolder.Plan(declared(views), new SliceScaffoldOptions
    {
        RootNamespace = "Clinic",
        ResolveType = resolve,
        WolverineHttp = false,
        ImplicitUsings = false,
        EventStore = "marten",
        MultiStreamProjectionBase = "Marten.Events.Projections.MultiStreamProjection",
        Documents = documents
    });

    private static string fileOf(ScaffoldPlan plan, string name) => plan.Files.Single(x => x.RelativePath.EndsWith(name + ".cs")).Code;

    [Theory]
    [InlineData(ScaffoldDocuments.Mutable)]
    [InlineData(ScaffoldDocuments.Immutable)]
    public void the_views_have_no_apply_methods_and_their_projections_fold_them(ScaffoldDocuments documents)
    {
        var result = plan(documents);

        fileOf(result, "SuiteLedger").ShouldNotContain("Apply(");
        fileOf(result, "SuiteRota").ShouldNotContain("Apply(");

        var ledger = fileOf(result, "SuiteLedgerProjection");
        ledger.ShouldContain("public class SuiteLedgerProjection : Marten.Events.Projections.MultiStreamProjection<SuiteLedger, Guid>");
        if (documents == ScaffoldDocuments.Mutable)
        {
            ledger.ShouldContain("public void Apply(SuiteAdded e, SuiteLedger suiteLedger)");
            ledger.ShouldContain("public void Apply(SuiteCleaned e, SuiteLedger suiteLedger)");
        }
        else
        {
            ledger.ShouldContain("public SuiteLedger Create(SuiteAdded e)");
            ledger.ShouldContain("public SuiteLedger Apply(SuiteCleaned e, SuiteLedger suiteLedger)");
        }

        var rota = fileOf(result, "SuiteRotaProjection");
        rota.ShouldContain("//     Marten.Events.Projections.SingleTagProjection<SuiteRota, SuiteNumber>");
        rota.ShouldContain("SuiteCleaned e, SuiteRota suiteRota)");
    }

#if NET10_0
    [Theory]
    [InlineData(ScaffoldDocuments.Mutable)]
    [InlineData(ScaffoldDocuments.Immutable)]
    public void the_projections_compile_against_martens_multi_stream_projection(ScaffoldDocuments documents)
    {
        var sources = plan(documents).Files
            .Where(x => x.AppendClass is null && x.InsertInto is null)
            .Where(x => x.RelativePath.Contains("SuiteLedger") || x.RelativePath.Contains("SuiteRota"))
            .Select(x => (Path: x.RelativePath, Content: x.Code))
            .ToList();
        sources.Count.ShouldBe(4);

        var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
            .Append(typeof(SuiteAdded).Assembly.Location)
            .Append(typeof(global::Marten.Events.Projections.MultiStreamProjection<,>).Assembly.Location)
            .Distinct(StringComparer.Ordinal)
            .Select(x => Microsoft.CodeAnalysis.MetadataReference.CreateFromFile(x));

        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("Clinic6720",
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
