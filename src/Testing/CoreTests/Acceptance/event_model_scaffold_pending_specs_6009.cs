using System.Text.Json;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Xunit;

namespace CoreTests.Acceptance;

// GH-6009: `scaffold --pending-specs` is opt-in. Without the flag the command writes exactly what it always wrote and
// never looks for a specification writer; with it, the writer WolverineFx.Bobcat.EventModel brings (stood in for here
// by one registered in the container) is handed the model and the plan, and what it reports is reported like every
// other scaffolded file. Core Wolverine has no writer of its own, so the flag alone is refused before anything is
// written.
public class event_model_scaffold_pending_specs_6009 : IDisposable
{
    private const string ModelName = "Clinic6009";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "wolverine-scaffold-6009-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    // Everything declared by name, so the skeletons are whole new files under --output and nothing in this
    // repository's own source is found to append to
    private static IHostBuilder hostBuilder(IPendingSpecScaffolder? scaffolder = null)
        => Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.ServiceName = ModelName;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Services.AddEventModel(ModelName, m => m.Slice("ConfirmVisit").InChapter("Visits")
                .TriggeredBy(TriggerKind.MessageHandler)
                .Command("ConfirmVisit").Against("Visit").Emits("VisitConfirmed")
                .Refuses("Visit is already confirmed"));

            if (scaffolder is not null) opts.Services.AddSingleton(scaffolder);
        });

    private sealed class RecordingScaffolder : IPendingSpecScaffolder
    {
        public List<PendingSpecRequest> Requests { get; } = [];

        public PendingSpecResult Scaffold(PendingSpecRequest request)
        {
            Requests.Add(request);
            return new PendingSpecResult(
                [new ScaffoldFile("../Clinic.Specs/Visits/ConfirmVisit.cs", "// a specification"), new ScaffoldFile("../Clinic.Specs/GlobalUsings.cs", "") { Mode = "merge" }],
                [
                    new ScaffoldNotice(ScaffoldNoticeKind.Wrote, "ConfirmVisit", "pending specification 'ConfirmVisit/confirm visit' for the declared slice.",
                        "../Clinic.Specs/Visits/ConfirmVisit.cs") { Code = ScaffoldNoticeCodes.PendingSpec }
                ]);
        }
    }

    private async Task<(bool Success, string Output)> scaffold(string output, IPendingSpecScaffolder? scaffolder, Action<ScaffoldInput>? configure = null)
    {
        var input = new ScaffoldInput
        {
            HostBuilder = hostBuilder(scaffolder),
            OutputFlag = output,
            NamespaceFlag = "Clinic",
            NameFlag = ModelName
        };
        configure?.Invoke(input);

        var original = Console.Out;
        var captured = new StringWriter();
        Console.SetOut(captured);
        try
        {
            return (await new ScaffoldCommand().Execute(input), captured.ToString());
        }
        finally
        {
            Console.SetOut(original);
        }
    }

    // GH-6522: a scaffolded path is written with the platform's separator, a backslash on Windows
    private static string slashed(string path) => path.Replace('\\', '/');

    private static Dictionary<string, string> filesUnder(string directory)
        => Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .ToDictionary(x => Path.GetRelativePath(directory, x).Replace('\\', '/'), File.ReadAllText)
            : new Dictionary<string, string>();

    [Fact]
    public async Task without_the_flag_the_command_writes_what_it_always_wrote_and_asks_for_no_specifications()
    {
        var scaffolder = new RecordingScaffolder();
        var plain = Path.Combine(_root, "plain", "Clinic");

        var (success, output) = await scaffold(plain, scaffolder);

        success.ShouldBeTrue(output);
        scaffolder.Requests.ShouldBeEmpty();
        output.ShouldNotContain("pending specification");

        // The handler with its guard and the aggregate it decides against: the whole of what scaffold writes
        var written = filesUnder(plain);
        written.Keys.OrderBy(x => x, StringComparer.Ordinal).ShouldBe(["Features/Visits/ConfirmVisit.cs", "Features/Visits/Visit.cs"]);
        written["Features/Visits/ConfirmVisit.cs"].ShouldContain("throw new InvalidOperationException(\"Visit is already confirmed\");");
        filesUnder(Path.Combine(_root, "plain")).Keys.ShouldAllBe(x => x.StartsWith("Clinic/"));

        // And with the flag the skeletons are the same files, byte for byte
        var flagged = Path.Combine(_root, "flagged", "Clinic");
        (await scaffold(flagged, scaffolder, x => x.PendingSpecsFlag = true)).Success.ShouldBeTrue();
        filesUnder(flagged).ShouldBe(written);
        scaffolder.Requests.Count.ShouldBe(1);
    }

    [Fact]
    public async Task the_flag_is_refused_before_anything_is_written_when_no_package_brings_a_specification_writer()
    {
        var output = Path.Combine(_root, "Clinic");

        var (success, text) = await scaffold(output, scaffolder: null, x => x.PendingSpecsFlag = true);

        success.ShouldBeFalse();
        text.ShouldContain("--pending-specs needs the WolverineFx.Bobcat.EventModel package");
        filesUnder(_root).ShouldBeEmpty();
    }

    [Fact]
    public async Task where_the_specifications_go_means_nothing_without_the_flag()
    {
        var output = Path.Combine(_root, "Clinic");

        var (success, text) = await scaffold(output, new RecordingScaffolder(), x => x.SpecsOutFlag = Path.Combine(_root, "Specs"));

        success.ShouldBeFalse();
        text.ShouldContain("pass --pending-specs with them");
        filesUnder(_root).ShouldBeEmpty();
    }

    [Fact]
    public async Task the_writer_is_handed_the_model_the_plan_and_where_things_go()
    {
        var scaffolder = new RecordingScaffolder();
        var output = Path.Combine(_root, "Clinic");
        var specs = Path.Combine(_root, "tests", "Specs");

        var (success, text) = await scaffold(output, scaffolder, x =>
        {
            x.PendingSpecsFlag = true;
            x.SpecsOutFlag = specs;
            x.SpecsNamespaceFlag = "Clinic.Behaviour";
        });

        success.ShouldBeTrue(text);
        var request = scaffolder.Requests.Single();
        request.Model.Name.ShouldBe(ModelName);
        request.Model.Slices.Single(SliceScaffolder.IsDeclaredOnly).RejectionReasons.ShouldBe(["Visit is already confirmed"]);
        // GH-6522: the plan's paths and the report use the platform's separator
        request.Plan.Files.Select(x => slashed(x.RelativePath)).ShouldBe(["Features/Visits/ConfirmVisit.cs", "Features/Visits/Visit.cs"], ignoreOrder: true);
        request.RootNamespace.ShouldBe("Clinic");
        request.OutputDirectory.ShouldBe(Path.GetFullPath(output));
        request.SpecsDirectory.ShouldBe(Path.GetFullPath(specs));
        request.SpecsNamespace.ShouldBe("Clinic.Behaviour");
        request.DryRun.ShouldBeFalse();
        request.Store.ShouldBeNull();

        // Reported like every other scaffolded file
        text = slashed(text);
        text.ShouldContain("WROTE Features/Visits/ConfirmVisit.cs -- ConfirmVisit: scaffolded.");
        text.ShouldContain("WROTE ../Clinic.Specs/Visits/ConfirmVisit.cs -- ConfirmVisit: pending specification 'ConfirmVisit/confirm visit' for the declared slice.");
    }

    [Fact]
    public async Task a_dry_run_is_passed_on_and_the_json_plan_lists_the_specifications()
    {
        var scaffolder = new RecordingScaffolder();
        var output = Path.Combine(_root, "Clinic");

        var (success, text) = await scaffold(output, scaffolder, x =>
        {
            x.PendingSpecsFlag = true;
            x.DryRunFlag = true;
            x.JsonFlag = true;
        });

        success.ShouldBeTrue(text);
        var request = scaffolder.Requests.Single();
        request.DryRun.ShouldBeTrue();
        request.SpecsDirectory.ShouldBeNull();
        request.SpecsNamespace.ShouldBeNull();
        filesUnder(_root).ShouldBeEmpty();

        // The captured console also holds whatever the host logged while it was built; the plan is the JSON object
        var normalized = text.ReplaceLineEndings("\n");
        using var json = JsonDocument.Parse(normalized[normalized.IndexOf("{\n", StringComparison.Ordinal)..]);
        json.RootElement.GetProperty("dryRun").GetBoolean().ShouldBeTrue();

        var files = json.RootElement.GetProperty("files").EnumerateArray()
            .Select(x => (Path: slashed(x.GetProperty("path").GetString()!), Mode: x.GetProperty("mode").GetString())).ToList();
        files.ShouldContain(("Features/Visits/ConfirmVisit.cs", "write"));
        files.ShouldContain(("../Clinic.Specs/Visits/ConfirmVisit.cs", "write"));
        files.ShouldContain(("../Clinic.Specs/GlobalUsings.cs", "merge"));

        var notice = json.RootElement.GetProperty("notices").EnumerateArray()
            .Single(x => x.GetProperty("code").GetString() == ScaffoldNoticeCodes.PendingSpec);
        notice.GetProperty("kind").GetString().ShouldBe("Wrote");
        notice.GetProperty("subject").GetString().ShouldBe("ConfirmVisit");
        slashed(notice.GetProperty("path").GetString()!).ShouldBe("../Clinic.Specs/Visits/ConfirmVisit.cs");
    }
}
