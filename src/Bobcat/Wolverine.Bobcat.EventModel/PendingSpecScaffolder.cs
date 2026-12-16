using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Bobcat.EventModel;
using Bobcat.EventModel.Emlang;
using Bobcat.EventModel.Scenarios;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace Wolverine.Bobcat.EventModel;

/// <summary>One pending specification <see cref="PendingSpecScaffolder"/> planned for a declared-only slice (GH-6009).</summary>
/// <param name="Slice">The slice, which is the specification's feature.</param>
/// <param name="Identity">The specification's <c>{Feature}/{Scenario}</c> identity, as a run reports it and a model links it.</param>
/// <param name="Method">The specification method's name.</param>
/// <param name="Refusal">The declared refusal the specification is for; null for the slice's success specification.</param>
public sealed record PendingSpec(string Slice, string Identity, string Method, string? Refusal)
{
    /// <summary>GH-6672: the specification is for one of the model's examples in which the command records nothing.</summary>
    public bool RecordsNothing { get; init; }

    /// <summary>
    /// GH-6685: the specification makes every send to this endpoint fail, so its sending failure rules
    /// (<see cref="SendingFailureRules"/>) decide what happens; null for any other specification.
    /// </summary>
    public string? SendsFailTo { get; init; }

    /// <summary>GH-6685: the sending failure rules of <see cref="SendsFailTo"/>, one line each.</summary>
    public IReadOnlyList<string> SendingFailureRules { get; init; } = [];
}

/// <summary>GH-6685. One pending raw-JSON contract test planned for a translation whose listener reads raw JSON.</summary>
/// <param name="Slice">The translation.</param>
/// <param name="Method">The test method's name.</param>
/// <param name="Listener">The listener's address.</param>
/// <param name="Message">The type the listener reads the JSON as.</param>
/// <param name="Unvalued">The members the model's examples give no value, which the sample leaves a TODO.</param>
public sealed record ContractTest(string Slice, string Method, string Listener, string Message, IReadOnlyList<string> Unvalued)
{
    /// <summary>Whether the test reads the sample as the listener would (<c>ReadRawMessageAsync&lt;T&gt;()</c>), which its transport supports.</summary>
    public bool ReadsAsTheListener { get; init; }
}

/// <summary>What <see cref="PendingSpecScaffolder.Plan"/> decided, before anything touches the disk (GH-6009).</summary>
/// <param name="SpecsDirectory">The spec project's directory, as a full path.</param>
/// <param name="SpecsNamespace">The spec project's root namespace.</param>
/// <param name="Files">
/// The files the writer generated: <c>GlobalUsings.cs</c> and <c>TestSupport.cs</c>, then one specification file per
/// slice, each relative to <paramref name="SpecsDirectory"/>. Empty when no slice gets a specification.
/// </param>
/// <param name="Specs">Every pending specification, with the file (relative to <paramref name="SpecsDirectory"/>) it is in.</param>
/// <param name="Skipped">One notice per declared-only slice that gets nothing, saying why.</param>
public sealed record PendingSpecPlan(
    string SpecsDirectory,
    string SpecsNamespace,
    IReadOnlyList<GeneratedFile> Files,
    IReadOnlyList<(PendingSpec Spec, string File)> Specs,
    IReadOnlyList<ScaffoldNotice> Skipped)
{
    /// <summary>GH-6666: what qualifies a type name a namespace would shadow, for the validation tests written beside the files.</summary>
    internal ShadowedTypeNames? Shadowed { get; init; }

    /// <summary>GH-6714. The Given vocabulary classes written for a DCB model's tag types, with the tag type each is for.</summary>
    internal IReadOnlyDictionary<string, string> TagVocabularies { get; init; } = new Dictionary<string, string>();

    /// <summary>GH-6685: the raw-JSON contract tests in <see cref="ContractsFile"/>, one per translation whose listener reads raw JSON.</summary>
    public IReadOnlyList<ContractTest> Contracts { get; init; } = [];
}

/// <summary>
/// GH-6009: <c>wolverine scaffold --pending-specs</c>. Writes one pending WolverineFx.Bobcat specification per
/// declared-only slice of the Event Model, and one per refusal the slice declares with <c>Refuses("...")</c>
/// (jasperfx#1297, the list <c>scaffold</c>'s guards come from), into the spec project, and the spec project around
/// them when the directory has none.
/// </summary>
/// <remarks>
/// <para>
/// <b>No second emitter.</b> Each slice is lowered to the scenario model <c>write-specs</c> reads
/// (<see cref="ScenarioModel"/>): its given events, its one act, its outcomes, with no values because a declaration
/// has none. <see cref="EmlangSpecWriter.WriteSkeletons"/> writes them, the writer <c>write-specs</c> uses, so a
/// skeleton and a board example of the same slice have the same shape and the same <c>{Feature}/{Scenario}</c>
/// identity rule.
/// </para>
/// <para>
/// <b>The act agrees with the skeleton <c>scaffold</c> writes for the slice</b>, which is what <c>write-specs --acts</c>
/// is for: a command slice declared <c>TriggeredBy(TriggerKind.Http)</c> or <c>TriggeredBy(TriggerKind.Human)</c> in an
/// application that maps Wolverine.Http endpoints is <c>WhenPosted</c> at the route the endpoint skeleton gets
/// (<see cref="SliceScaffolder.ScaffoldsHttp"/>, GH-6085); any other command is <c>WhenReceived</c>, because every other
/// trigger is scaffolded as a message handler.
/// </para>
/// <para>
/// <b>Given events come from the model, never from a guess.</b> A slice that starts its stream arranges nothing. A
/// slice that decides against an aggregate is given the events of the slices that declare
/// <c>StartsStream&lt;TAggregate&gt;()</c>, since the stream has to exist; when the model declares none, the
/// specification says so in a comment and arranges nothing.
/// </para>
/// <para>
/// <b>A slice that has a specification gets nothing.</b> One bound on the model (<c>LinksToSpecification</c>, a
/// board import), or a class bound to its <c>[BobcatFeature]</c> anywhere in the spec project, means somebody already
/// specifies the slice, and a skeleton beside theirs would be a duplicate to delete. No file is ever overwritten.
/// </para>
/// <para>
/// <b>A specification names only types that exist</b>, in the application or among the files the scaffold planned,
/// so the spec project compiles. A slice with a name-only type nothing wrote (a command with no declared trigger is
/// not scaffolded) is reported and left for the next run.
/// </para>
/// </remarks>
public sealed class PendingSpecScaffolder : IPendingSpecScaffolder
{
    private static readonly IReadOnlyDictionary<string, string> None = new Dictionary<string, string>();

    public PendingSpecResult Scaffold(PendingSpecRequest request)
    {
        var plan = Plan(request);
        var files = new List<ScaffoldFile>();
        var notices = new List<ScaffoldNotice>(plan.Skipped);
        if (plan.Specs.Count == 0 && plan.Contracts.Count == 0) return new PendingSpecResult(files, notices);

        string relative(string path) => Path.GetRelativePath(request.OutputDirectory, path).Replace('\\', '/');
        string full(string file) => Path.Combine(plan.SpecsDirectory, file.Replace('/', Path.DirectorySeparatorChar));

        void write(string path, string content)
        {
            if (request.DryRun) return;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content); // UTF-8 without a BOM
        }

        // The specification files first: a file in the way is reported and left, like every scaffolded file
        var written = new HashSet<string>(StringComparer.Ordinal);
        foreach (var file in plan.Files.Skip(2).Where(x => !IsMergedFile(x.Path)))
        {
            var path = full(file.Path);
            if (File.Exists(path))
            {
                foreach (var slice in plan.Specs.Where(x => x.File == file.Path).Select(x => x.Spec.Slice).Distinct())
                {
                    notices.Add(new ScaffoldNotice(ScaffoldNoticeKind.Exists, slice,
                            "the specification file already exists and was left exactly as it is.", relative(path))
                        { Code = ScaffoldNoticeCodes.FileExists });
                }

                continue;
            }

            write(path, file.Content);
            written.Add(file.Path);
            files.Add(new ScaffoldFile(relative(path), file.Content));

            foreach (var (spec, _) in plan.Specs.Where(x => x.File == file.Path))
            {
                notices.Add(new ScaffoldNotice(ScaffoldNoticeKind.Wrote, spec.Slice,
                    spec.SendsFailTo is { } destination
                        ? $"pending specification '{spec.Identity}': every send to {destination} fails (SimulateSendFailures in InitializeAsync, RestoreSends in DisposeAsync), " +
                          $"so its sending failure rules decide what happens -- {string.Join(" ", spec.SendingFailureRules.Select(x => x.TrimEnd('.') + "."))} " +
                          "Assert what they cause; ThenSendAttempts and ThenNoOutgoingEnvelopesFor check the sends and the outbox, " +
                          "and the durable outbox stays the application's choice."
                    : spec.Refusal is not null && spec.RecordsNothing
                        ? $"pending specification '{spec.Identity}' for the declared refusal \"{spec.Refusal}\", which records nothing: only an automation issues the command."
                    : spec.Refusal is not null ? $"pending specification '{spec.Identity}' for the declared refusal \"{spec.Refusal}\"."
                    : spec.RecordsNothing ? $"pending specification '{spec.Identity}' for the model's example in which the command records nothing."
                    : $"pending specification '{spec.Identity}' for the declared slice.",
                    relative(path)) { Code = ScaffoldNoticeCodes.PendingSpec });
            }

            // GH-6649: beside the specifications of an endpoint whose Validate the scaffold wrote, a pending unit test per
            // refusal that calls that pure function directly
            foreach (var slice in plan.Specs.Where(x => x.File == file.Path && x.Spec.SendsFailTo is null).Select(x => x.Spec.Slice).Distinct(StringComparer.Ordinal))
            {
                if (request.Plan.Validations.FirstOrDefault(x => x.Slice == slice) is not { } validation) continue;

                var testsFile = file.Path[..^".cs".Length] + "ValidationTests.cs";
                var testsPath = full(testsFile);
                if (File.Exists(testsPath))
                {
                    notices.Add(new ScaffoldNotice(ScaffoldNoticeKind.Exists, slice,
                            "the validation tests file already exists and was left exactly as it is.", relative(testsPath))
                        { Code = ScaffoldNoticeCodes.FileExists });
                    continue;
                }

                var globalUsings = plan.Files.Single(x => x.Path == EmlangSpecWriter.GlobalUsingsFile).Content;
                var tests = ValidationTests(validation, namespaceOf(file.Content) ?? plan.SpecsNamespace, globalUsings);
                if (plan.Shadowed is { } shadowed) tests = shadowed.Qualify(tests);
                write(testsPath, tests);
                files.Add(new ScaffoldFile(relative(testsPath), tests));
                notices.Add(new ScaffoldNotice(ScaffoldNoticeKind.Wrote, slice,
                        $"pending unit test(s) of {validation.ClassName}.Validate, one per declared refusal " +
                        $"({string.Join(", ", validation.Refusals.Select(x => $"\"{x}\""))}), each skipped until its arrangement and rule are written.",
                        relative(testsPath))
                    { Code = ScaffoldNoticeCodes.PendingSpec });
            }
        }

        // GH-6685: the raw-JSON contract tests and the Given vocabulary are written once, then gain what they lack
        var contractsWritten = false;
        foreach (var file in plan.Files.Where(x => IsMergedFile(x.Path)))
        {
            var givens = file.Path.StartsWith(GivenVocabulary.Folder + "/", StringComparison.Ordinal);
            if (givens && written.Count == 0) continue;

            var path = full(file.Path);
            IReadOnlyList<string>? added = null;
            if (!File.Exists(path))
            {
                write(path, file.Content);
                files.Add(new ScaffoldFile(relative(path), file.Content));
                if (givens)
                {
                    // GH-6714: a DCB model's vocabulary is per tag type
                    var vocabulary = Path.GetFileNameWithoutExtension(file.Path);
                    var of = plan.TagVocabularies.TryGetValue(vocabulary, out var tag)
                        ? $"the events tagged by {tag}"
                        : $"the {vocabulary[..^"Events".Length]} stream";
                    notices.Add(projectFile($"the shared Given vocabulary of {of}, " +
                                            "brought into every specification with global using static. Extend it or rename its factories: the next run arranges with them.",
                        relative(path)));
                }
            }
            else if (SpecMerge.MergeMembers(File.ReadAllText(path), file.Content, path) is { Content: { } merged } result)
            {
                write(path, merged);
                files.Add(new ScaffoldFile(relative(path), merged) { Mode = "merge" });
                added = result.Added;
                if (givens) notices.Add(projectFile($"added {string.Join(", ", added)}, which the new specifications arrange with.", relative(path)));
            }
            else
            {
                continue;
            }

            if (givens) continue;

            contractsWritten = true;
            foreach (var contract in plan.Contracts.Where(x => added is null || added.Any(a => a.EndsWith("." + x.Method, StringComparison.Ordinal))))
            {
                notices.Add(new ScaffoldNotice(ScaffoldNoticeKind.Wrote, contract.Slice,
                        $"pending raw-JSON contract test {contract.Method}: {contract.Listener} reads each message as {contract.Message} " +
                        (contract.ReadsAsTheListener
                            ? "(ReceiveRawJson<T>()), so the test reads a literal sample as the listener would, with ReadRawMessageAsync<T>(). "
                            : "(ReceiveRawJson<T>()), so the test reads a literal sample with the endpoint's serializer: its transport cannot read a raw payload as its listener would yet. ") +
                        (contract.Unvalued.Count == 0
                            ? "The sample is the model's example: check it is what the other system sends, then remove Skip."
                            : $"The model's examples give no value for {string.Join(", ", contract.Unvalued)}: write what the other system sends, then remove Skip."),
                        relative(path))
                    { Code = ScaffoldNoticeCodes.PendingSpec });
            }
        }

        // GH-6703: a contract test added on its own still brings its message's namespace into the global usings, when this
        // run planned specifications; a run that planned none only adds to a spec project that has them already
        if ((written.Count == 0 && !contractsWritten) || plan.Specs.Count == 0) return new PendingSpecResult(files, notices);

        // GlobalUsings.cs gains the namespaces it lacks; TestSupport.cs is written once and never merged into
        var usings = plan.Files.Single(x => x.Path == EmlangSpecWriter.GlobalUsingsFile);
        var usingsPath = full(usings.Path);
        if (!File.Exists(usingsPath))
        {
            write(usingsPath, usings.Content);
            files.Add(new ScaffoldFile(relative(usingsPath), usings.Content));
            notices.Add(projectFile("the spec project's global usings.", relative(usingsPath)));
        }
        else if (SpecMerge.MergeGlobalUsings(File.ReadAllText(usingsPath), usings.Content, usingsPath) is { Content: { } merged } result)
        {
            write(usingsPath, merged);
            files.Add(new ScaffoldFile(relative(usingsPath), merged) { Mode = "merge" });
            notices.Add(projectFile($"added global using {string.Join(", ", result.Added)}, which the new specifications need.", relative(usingsPath)));
        }

        var support = plan.Files.Single(x => x.Path == EmlangSpecWriter.TestSupportFile);
        var supportPath = full(support.Path);
        if (!File.Exists(supportPath))
        {
            write(supportPath, support.Content);
            files.Add(new ScaffoldFile(relative(supportPath), support.Content));
            notices.Add(projectFile("the fixture and the base specification classes; it starts the application's own host through Alba.", relative(supportPath)));
        }

        // The project around them, when the directory has none, and what the application needs for them to run
        var appProject = SpecProjectWriter.FindAppProject(request.OutputDirectory);
        var project = SpecProjectWriter.Plan(new SpecProjectRequest(plan.SpecsDirectory, plan.SpecsNamespace, request.Model.Name, appProject)
        {
            // GH-6621: no banners in anything the scaffold writes
            Banners = false
        });

        foreach (var file in project.Files)
        {
            var content = file.Content;
            write(file.Path, content);
            files.Add(new ScaffoldFile(relative(file.Path), content));
            notices.Add(projectFile(Path.GetExtension(file.Path) == ".csproj"
                ? "the spec project, on xunit.v3 and Microsoft.Testing.Platform; the directory had none."
                : "written with the spec project.", relative(file.Path)));
        }

        // GH-6621: the spec project goes into the solution, rather than a warning saying how to put it there
        var csproj = project.Files.Concat(project.Kept).Select(x => x.Path)
            .FirstOrDefault(x => x.EndsWith(".csproj", StringComparison.OrdinalIgnoreCase));
        var solved = new HashSet<ImportCallout>();
        foreach (var callout in project.Callouts.Where(x => x.Code == ImportCalloutCodes.SpecProjectNotInSolution && x.File is { Length: > 0 } && csproj is not null))
        {
            var solution = callout.File!;
            var failure = request.DryRun ? null : SpecProjectWriter.AddToSolution(solution, csproj!, appProject);
            if (failure is not null) continue;

            solved.Add(callout);
            files.Add(new ScaffoldFile(relative(solution), "") { Mode = "merge" });
            notices.Add(projectFile($"added the spec project, {Path.GetFileName(csproj)}, to {Path.GetFileName(solution)}.", relative(solution)));
        }

        // GH-6621 (GH-6610): the test host stubs out the application's brokers, and TestSupport.cs says when to stop
        var externalSystems = ExternalSystemsOf(request.Model);
        var talksTo = request.ExternalTransports.Count > 0
            ? $"listens to or publishes on {EmlangSpecWriter.OxfordList(request.ExternalTransports)}"
            : externalSystems.Count > 0 ? $"talks to {EmlangSpecWriter.ExternalSystemsPhrase(externalSystems)} through a transport" : null;
        if (talksTo is not null && files.Any(x => x.RelativePath.EndsWith(EmlangSpecWriter.TestSupportFile, StringComparison.Ordinal)))
        {
            notices.Add(new ScaffoldNotice(ScaffoldNoticeKind.Edit, "spec project",
                    $"the application {talksTo}, which the test host stubs out with " +
                    "DisableAllExternalWolverineTransports() so the specifications need no broker. Remove that line in TestSupport.cs to run them " +
                    "against a real broker, and track the messages that go out to it with IncludeExternalTransports().",
                    relative(supportPath))
                { Code = ScaffoldNoticeCodes.SpecProjectCheck });
        }

        foreach (var callout in project.Callouts.Where(x => x.Code != ImportCalloutCodes.SpecProjectFileKept && !solved.Contains(x)))
        {
            notices.Add(new ScaffoldNotice(ScaffoldNoticeKind.Warning, "spec project",
                    callout.Fix is { Length: > 0 } fix ? $"{callout.Message} Fix: {fix.Replace("\n", " ")}" : callout.Message,
                    callout.File is { Length: > 0 } file ? relative(file) : null)
                { Code = ScaffoldNoticeCodes.SpecProjectCheck });
        }

        return new PendingSpecResult(files, notices);
    }

    /// <summary>
    /// GH-6649. The pending unit tests of one endpoint's <c>Validate</c>: plain xUnit, one skipped test per declared refusal,
    /// each building the arguments with Bobcat's <c>Specify&lt;T&gt;().Build()</c> and asserting that the refusal's message
    /// is among what <c>Validate</c> yields. The arrangement that makes the refusal true is the TODO.
    /// </summary>
    internal static string ValidationTests(ScaffoldValidation validation, string @namespace, string globalUsings)
    {
        var lines = new List<string>();
        var usings = validation.Namespaces
            .Where(x => x != @namespace && !globalUsings.Contains($"global using {x};", StringComparison.Ordinal))
            .ToList();
        foreach (var ns in usings) lines.Add($"using {ns};");
        if (usings.Count > 0) lines.Add("");

        lines.Add($"namespace {@namespace};");
        lines.Add("");
        lines.Add($"public class {EmlangSpecWriter.MethodName(validation.Slice)}_validation_tests");
        lines.Add("{");

        var types = validation.Parameters.Select(x => x.Type.TrimEnd('?')).ToList();
        var arguments = string.Join(", ", validation.Parameters.Select(x => x.Name));
        // GH-6666: a type the scaffold wrote global::-qualified is described by its own name
        var names = types.Select(x => x.StartsWith("global::", StringComparison.Ordinal) ? x["global::".Length..].Split('.')[^1] : x).ToList();
        var described = names.Count switch
        {
            1 => names[0],
            _ => string.Join(", ", names.Take(names.Count - 1)) + " and " + names[^1]
        };

        var methods = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < validation.Refusals.Count; i++)
        {
            var reason = validation.Refusals[i];
            var method = EmlangSpecWriter.MethodName(reason);
            for (var n = 2; !methods.Add(method); n++) method = EmlangSpecWriter.MethodName($"{reason} {n}");

            if (i > 0) lines.Add("");
            lines.Add($"    [Fact(Skip = \"Pending: arrange what makes the refusal true, write its rule in {validation.ClassName}.Validate, then remove Skip\")]");
            lines.Add($"    public void {method}()");
            lines.Add("    {");
            lines.Add($"        // TODO: the {described} that make {quote(reason)} true");
            for (var p = 0; p < validation.Parameters.Count; p++)
            {
                lines.Add($"        var {validation.Parameters[p].Name} = Specifications.Specify<{types[p]}>().Build();");
            }

            lines.Add("");
            lines.Add($"        Assert.Contains({quote(reason)}, {validation.ClassName}.Validate({arguments}));");
            lines.Add("    }");
        }

        lines.Add("}");
        return string.Join("\n", lines) + "\n";
    }

    private static string quote(string text) => "\"" + text.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";

    /// <summary>GH-6685. The file the raw-JSON contract tests are written to, under the spec project.</summary>
    public const string ContractsFile = "Contracts/RawJsonContracts.cs";

    /// <summary>GH-6685. A file written once and extended on a re-run: a Given vocabulary class, or the raw-JSON contract tests.</summary>
    internal static bool IsMergedFile(string path)
        => path == ContractsFile || path.StartsWith(GivenVocabulary.Folder + "/", StringComparison.Ordinal);

    // The namespace a generated specification file declares
    private static string? namespaceOf(string content)
        => Regex.Match(content, @"^namespace\s+([\w.]+)\s*;", RegexOptions.Multiline) is { Success: true } match ? match.Groups[1].Value : null;

    private static ScaffoldNotice projectFile(string message, string path)
        => new(ScaffoldNoticeKind.Wrote, "spec project", message, path) { Code = ScaffoldNoticeCodes.SpecProjectFile };

    private static ScaffoldNotice skipped(EventModelSliceDescriptor slice, string message, string? path = null)
        => new(ScaffoldNoticeKind.Skipped, slice.Name, message, path) { Code = ScaffoldNoticeCodes.PendingSpecSkipped };

    /// <summary>
    /// Which slices get which pending specifications, and the files that hold them. Reads the spec project to see
    /// what is already specified; writes nothing.
    /// </summary>
    public static PendingSpecPlan Plan(PendingSpecRequest request)
    {
        var specsNamespace = request.SpecsNamespace is { Length: > 0 } given ? given : request.RootNamespace + ".Specs";

        // As write-specs resolves --specs-out: a sibling of the output directory, named for the spec namespace
        var output = Path.GetFullPath(request.OutputDirectory);
        var specsDirectory = Path.GetFullPath(request.SpecsDirectory is { Length: > 0 } directory
            ? directory
            : Path.Combine(Path.GetDirectoryName(output) ?? output, specsNamespace));

        var index = SourceIndex.Scan(specsDirectory);
        var known = new KnownTypes(request);

        var model = new ImportedEventModel { Schema = 1, Model = request.Model.Name, Namespace = request.RootNamespace };
        var scenarios = new Dictionary<CuratedSlice, IReadOnlyList<ScenarioModel>>(ReferenceEqualityComparer.Instance);
        var planned = new List<(CuratedSlice Slice, List<PendingSpec> Specs, EventModelSliceDescriptor Declared)>();
        var notices = new List<ScaffoldNotice>();

        foreach (var slice in request.Model.Slices.Where(SliceScaffolder.IsDeclaredOnly).OrderBy(x => x.Name, StringComparer.Ordinal))
        {
            // GH-6621: a specification with a body and nothing written for it is an example the model carries, which the
            // skeletons arrange from; only a specification the model links to -- one that is written -- means the slice
            // is specified already
            if (slice.Specifications.Any(x => x.Body is null))
            {
                notices.Add(skipped(slice,
                    $"the model already binds {slice.Specifications.Count} specification(s) to the slice ({string.Join(", ", slice.Specifications.Select(x => $"'{x.Identity}'"))}), so no pending specification was written."));
                continue;
            }

            if (index.FilesWithFeature(slice.Name) is { Count: > 0 } holders)
            {
                notices.Add(skipped(slice,
                    $"the spec project already has a class bound to [BobcatFeature(\"{slice.Name}\")], so no pending specification was written.",
                    Path.GetRelativePath(output, holders[0]).Replace('\\', '/')));
                continue;
            }

            var lowered = Lower(request.Model, slice, request.WolverineHttp, request.ResolveType);

            // GH-6047 (jasperfx#1308): a specification arranged from a guessed hint says so where it is written. The
            // scaffold's own report carries the notice for the slice; this is the same guess in the file
            if (EventModelInferredHints.TodoLines(slice) is { Count: > 0 } guesses)
            {
                var guessed = string.Join("\n", guesses);
                lowered = lowered with { Scenarios = lowered.Scenarios.Select(x => x with { Note = join(x.Note, guessed) }).ToList() };
            }

            if (lowered.Scenarios.Count == 0)
            {
                notices.Add(skipped(slice, lowered.Reason ?? "the slice declares nothing a specification could state."));
                continue;
            }

            var missing = lowered.Types.Where(x => !known.Has(x)).Select(x => x.Name).Distinct(StringComparer.Ordinal).ToList();
            if (missing.Count > 0)
            {
                notices.Add(skipped(slice,
                    $"its specification would name {string.Join(", ", missing)}, which {(missing.Count == 1 ? "is" : "are")} declared by name only and the scaffold did not write "
                    + "(see the slice's own notice), so the spec project would not compile. No pending specification was written; scaffold again once the slice has its skeleton."));
                continue;
            }

            foreach (var type in lowered.Types) known.Use(type);

            model.Slices.Add(lowered.Slice);
            scenarios[lowered.Slice] = lowered.Scenarios;
            planned.Add((lowered.Slice, lowered.Scenarios
                .Select(x => new PendingSpec(slice.Name, SpecificationIdentity.Of(slice.Name, EmlangSpecWriter.ScenarioTitle(x.Name)),
                    EmlangSpecWriter.MethodName(x.Name),
                    x.Refuses ? ((Refusal)x.Outcomes.First(o => o is Refusal)).Reason : lowered.RefusalsRecordingNothing.GetValueOrDefault(x.Name))
                {
                    RecordsNothing = x.Name != slice.Name && x.Outcomes.Count > 0 && x.Outcomes.All(o => o is NothingEmitted)
                })
                .ToList(), slice));
        }

        if (planned.Count == 0) return contractsOnly(request, specsDirectory, specsNamespace, notices);

        var stringKeyed = StringKeyedStreams(request.Model, request.ResolveType, request.StreamIdentity);

        // GH-6685: one class of Given factories per aggregate, read first from the spec project's Givens folder, so a
        // factory the developer renamed or extended is the one the new specifications call
        var givens = GivenVocabulary.Read(specsDirectory, TypesOf(request.Model).Select(x => x.Name).Concat(known.PlannedNames));
        var streamEvents = StreamEventsOf(request.Model, known);
        var tagEvents = TagEventsOf(request.Model, known, streamEvents);

        // GH-6685: a slice publishing to an endpoint with sending failure rules gets a pending specification of what they do
        var deliveries = new Dictionary<string, IReadOnlyList<EmlangSpecWriter.DeliveryFailure>>(StringComparer.Ordinal);
        foreach (var (curatedSlice, _, declared) in planned)
        {
            if (index.FilesWithFeature(EmlangSpecWriter.DeliveryFailureFeature(declared.Name)) is { Count: > 0 }) continue;
            if (DeliveryFailuresOf(request, declared) is { Count: > 0 } failures) deliveries[curatedSlice.Name] = failures;
        }

        var generated = EmlangSpecWriter.WriteSkeletons(model, scenarios, known.Namespaces, request.RootNamespace, specsNamespace, request.Store,
            new EmlangSpecWriter.SkeletonOptions
            {
                StringKeyedStreams = stringKeyed,
                SingleStreamViews = SingleStreamViews(request.Model),
                ExternalTransports = request.ExternalTransports,
                ExternalSystems = ExternalSystemsOf(request.Model),
                GivenIdentity = (@event, aggregate) => GivenIdentityOf(request.Model, request.ResolveType, stringKeyed, @event, aggregate),
                StreamEvents = streamEvents,
                TagEvents = tagEvents,
                DeliveryFailures = deliveries,
                Givens = givens
            });

        // GH-6666: a chapter named after a type the specifications name -- InChapter("Cart") beside the aggregate Cart --
        // makes that name the chapter's namespace, so the type is written global::-qualified wherever it would be shadowed
        var shadowed = known.Shadowing(request.Model, request.RootNamespace, specsNamespace, generated.Files);
        var files = generated.Files.Select(x => x with { Content = shadowed.Qualify(x.Content) }).ToList();

        // GlobalUsings.cs, TestSupport.cs, then one file per slice with scenarios, in the model's order, then each delivery
        // failure specification's file in the same order, then the Given vocabulary
        var specs = new List<(PendingSpec, string)>();
        for (var i = 0; i < planned.Count; i++)
        {
            foreach (var spec in planned[i].Specs) specs.Add((spec, files[i + 2].Path));
        }

        var next = planned.Count + 2;
        foreach (var (curatedSlice, _, declared) in planned)
        {
            var failures = deliveries.GetValueOrDefault(curatedSlice.Name) ?? [];
            for (var i = 0; i < failures.Count; i++)
            {
                var feature = EmlangSpecWriter.DeliveryFailureFeature(declared.Name, i);
                var scenario = EmlangSpecWriter.DeliveryFailureScenario(failures[i]);
                specs.Add((new PendingSpec(declared.Name, SpecificationIdentity.Of(feature, EmlangSpecWriter.ScenarioTitle(scenario)),
                    EmlangSpecWriter.MethodName(scenario), null)
                {
                    SendsFailTo = failures[i].Destination, SendingFailureRules = failures[i].Rules
                }, files[next++].Path));
            }
        }

        // GH-6685: a raw-JSON contract test per translation whose listener reads raw JSON, in one file. GH-6703: every such
        // translation, whether or not this run plans its specifications -- its handler may be written already, and its
        // listener wired after the run that wrote them
        // The global usings the spec project has, and those this run merges into them
        var usings = files.Single(x => x.Path == EmlangSpecWriter.GlobalUsingsFile).Content + existingGlobalUsings(specsDirectory);
        var contracts = RawJsonContractWriter.Plan(request, translationsOf(request.Model), specsNamespace, type => contractTypeName(type, usings));
        if (contracts.File is { } contractsFile)
        {
            // The message is the translation's own, whose namespace its specification already brought into the global usings
            files.Add(contractsFile with { Content = shadowed.Qualify(contractsFile.Content) });
        }

        return new PendingSpecPlan(specsDirectory, specsNamespace, files, specs, notices)
        {
            Shadowed = shadowed, Contracts = contracts.Tests, TagVocabularies = givens.TagClasses
        };
    }

    /// <summary>
    /// GH-6714. Every event of a DCB model that the model puts on no aggregate's stream, in the model's order, with the
    /// vocabulary class of the first tag type the model reports it carries: what each tag type's Given class has a factory
    /// for. A DCB model has no stream per aggregate to share givens by, so it shares them by tag type, as the
    /// HotelManagement rehearsal's hand-written <c>RoomHistory</c>, <c>GuestHistory</c> and <c>BookingHistory</c> did.
    /// </summary>
    private static IReadOnlyList<(string Vocabulary, string Tag, string Event)> TagEventsOf(EventModelDescriptor model, KnownTypes known,
        IReadOnlyList<(string Aggregate, string Event)> streamEvents)
    {
        if (!model.Slices.Any(x => x.DeciderModel is not null || x.Reads.Count > 0)) return [];

        var tagged = EventModelBoundaryQueries.KnownEventTags(model);
        var aggregates = streamEvents.Select(x => x.Aggregate).ToHashSet(StringComparer.Ordinal);
        var events = new List<(string, string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var @event in model.Slices.SelectMany(x => x.EmittedEvents.Concat(x.ConsumedEvents)))
        {
            if (!seen.Add(@event.Name) || !known.Has(@event) || streamOf(model, @event) is not null) continue;
            if (tagged.FirstOrDefault(x => EventModelSliceDescriptor.SameType(x.Event, @event)) is not { Tags: [var tag, ..] }) continue;
            if (model.Tags.FirstOrDefault(x => string.Equals(x.Name, tag, StringComparison.Ordinal))?.Type is not { Name.Length: > 0 } tagType) continue;

            known.Use(@event);
            events.Add((TagVocabularyOf(tagType.Name, aggregates), tagType.Name, @event.Name));
        }

        return events;
    }

    private static readonly string[] TagSuffixes = ["Id", "Number", "Email", "Key", "Code"];

    /// <summary>
    /// GH-6714. The name of a tag type's Given vocabulary: what the tag identifies, its type's name without a trailing
    /// <c>Id</c>, <c>Number</c>, <c>Email</c>, <c>Key</c> or <c>Code</c> (<c>RoomNumber</c> -&gt; <c>Room</c>, <c>GuestEmail</c>
    /// -&gt; <c>Guest</c>), else the whole name. The whole name, too, when an aggregate's vocabulary has the shorter one.
    /// </summary>
    internal static string TagVocabularyOf(string tagType, IReadOnlySet<string> aggregates)
    {
        foreach (var suffix in TagSuffixes)
        {
            if (tagType.Length <= suffix.Length || !tagType.EndsWith(suffix, StringComparison.Ordinal)) continue;

            var subject = tagType[..^suffix.Length];
            return aggregates.Contains(subject) ? tagType : subject;
        }

        return tagType;
    }

    // GH-6703: the translations, in the order the specifications are planned in
    private static IEnumerable<EventModelSliceDescriptor> translationsOf(EventModelDescriptor model)
        => model.Slices.Where(x => x.Pattern == SlicePattern.Translation).OrderBy(x => x.Name, StringComparer.Ordinal);

    private static string existingGlobalUsings(string specsDirectory)
    {
        var path = Path.Combine(specsDirectory, EmlangSpecWriter.GlobalUsingsFile);
        return File.Exists(path) ? File.ReadAllText(path) : "";
    }

    // A message type as a contract test names it: its own name where the spec project's global usings bring its namespace in
    private static string contractTypeName(Type type, string globalUsings)
        => type.Namespace is not { Length: > 0 } ns || globalUsings.Contains($"global using {ns};", StringComparison.Ordinal)
            ? type.Name
            : "global::" + type.FullName!.Replace('+', '.');

    /// <summary>
    /// GH-6703. No slice gets a pending specification this run, but a translation's listener reads raw JSON: its contract
    /// test still goes into the spec project, which an earlier run wrote. Without one there is no fixture for the test to
    /// run in, so it is reported instead, and written by the run that writes the spec project.
    /// </summary>
    private static PendingSpecPlan contractsOnly(PendingSpecRequest request, string specsDirectory, string specsNamespace,
        List<ScaffoldNotice> notices)
    {
        var contracts = RawJsonContractWriter.Plan(request, translationsOf(request.Model), specsNamespace,
            type => contractTypeName(type, existingGlobalUsings(specsDirectory)));
        if (contracts.File is not { } file) return new PendingSpecPlan(specsDirectory, specsNamespace, [], [], notices);

        if (!File.Exists(Path.Combine(specsDirectory, EmlangSpecWriter.TestSupportFile)))
        {
            foreach (var contract in contracts.Tests)
            {
                notices.Add(new ScaffoldNotice(ScaffoldNoticeKind.Skipped, contract.Slice,
                        $"pending raw-JSON contract test {contract.Method} not written: {contract.Listener} reads each message as {contract.Message} " +
                        $"(ReceiveRawJson<T>()), but {specsDirectory} has no spec project ({EmlangSpecWriter.TestSupportFile}) for it to run in. " +
                        "The run that writes the first pending specification writes the spec project and the test with it.")
                    { Code = ScaffoldNoticeCodes.PendingSpecSkipped });
            }

            return new PendingSpecPlan(specsDirectory, specsNamespace, [], [], notices);
        }

        return new PendingSpecPlan(specsDirectory, specsNamespace, [file], [], notices) { Contracts = contracts.Tests };
    }

    /// <summary>
    /// GH-6685. Every event the model stores on each aggregate's stream, in the model's order, where the specifications
    /// may name both: what each aggregate's Given class has a factory for.
    /// </summary>
    private static IReadOnlyList<(string Aggregate, string Event)> StreamEventsOf(EventModelDescriptor model, KnownTypes known)
    {
        var pairs = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var @event in model.Slices.SelectMany(x => x.EmittedEvents.Concat(x.ConsumedEvents)))
        {
            if (!seen.Add(@event.Name) || !known.Has(@event)) continue;
            if (streamOf(model, @event) is not { } stream || !known.Has(stream)) continue;

            known.Use(@event);
            pairs.Add((stream.Name, @event.Name));
        }

        return pairs;
    }

    /// <summary>
    /// GH-6685. The member of an event that holds an aggregate's stream id, as the application's type declares it:
    /// <c>{Aggregate}Id</c>, else <c>Id</c>, of the type the stream is keyed by. Null when the type is not the application's
    /// yet, or names none.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Design-time scaffold: the application's own types, read to write code against them.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Design-time scaffold: the application's own types, read to write code against them.")]
    internal static (string Member, string Type)? GivenIdentityOf(EventModelDescriptor model, Func<TypeDescriptor, Type?> resolveType,
        IReadOnlyCollection<string> stringKeyed, string @event, string aggregate)
    {
        if (TypesOf(model).FirstOrDefault(x => x.Name == @event) is not { } descriptor || resolveType(descriptor) is not { } type) return null;

        var key = stringKeyed.Contains(aggregate) ? typeof(string) : typeof(Guid);
        foreach (var name in new[] { aggregate + "Id", "Id" })
        {
            var memberType = type.GetProperty(name)?.PropertyType ?? type.GetField(name)?.FieldType;
            if (memberType is null) continue;

            return (Nullable.GetUnderlyingType(memberType) ?? memberType) == key ? (name, key == typeof(string) ? "string" : "Guid") : null;
        }

        return null;
    }

    /// <summary>
    /// GH-6685. What the sending failure rules of the endpoints a slice publishes to do, one delivery failure specification
    /// per endpoint, each naming the messages the slice publishes there.
    /// </summary>
    internal static IReadOnlyList<EmlangSpecWriter.DeliveryFailure> DeliveryFailuresOf(PendingSpecRequest request, EventModelSliceDescriptor slice)
    {
        var failures = new List<EmlangSpecWriter.DeliveryFailure>();
        foreach (var destination in request.SendingFailureRoutes
                     .Where(route => slice.PublishedMessages.Any(m => SameMessage(m, route.MessageType, request.ResolveType)))
                     .GroupBy(x => x.Destination))
        {
            var messages = slice.PublishedMessages.Where(m => destination.Any(r => SameMessage(m, r.MessageType, request.ResolveType)))
                .Select(x => x.Name).Distinct(StringComparer.Ordinal).ToList();
            var route = destination.First();
            failures.Add(new EmlangSpecWriter.DeliveryFailure(messages, destination.Key.ToString(), FieldFor(route.EndpointName, request.Model),
                route.Rules)
            {
                SendAttempts = route.SendAttempts,
                MessageStore = request.Store is not null
            });
        }

        return failures;
    }

    /// <summary>Whether a model's message is the type a route or a listener names by its full name.</summary>
    internal static bool SameMessage(TypeDescriptor message, string fullName, Func<TypeDescriptor, Type?> resolveType)
        => resolveType(message)?.FullName == fullName || message.FullName == fullName
           || message.Name == fullName.Split('.', '+').Last();

    // The field holding the endpoint's address: its name in Pascal case, unless a type has that name
    private static string FieldFor(string endpointName, EventModelDescriptor model)
    {
        var name = SliceScaffolder.IdentifierFor(endpointName);
        if (name.Length == 0 || !char.IsLetter(name[0])) return "Destination";
        return TypesOf(model).Any(x => x.Name == name) ? name + "Endpoint" : name;
    }

    /// <summary>
    /// GH-6509: the aggregates whose stream the application keys by a string, as <c>scaffold</c> reads a stream's identity
    /// (<see cref="SliceScaffolder.StreamKeyOf"/>): a key the command carries, so a skeleton arranges that stream with
    /// a string, as the handler <c>scaffold</c> writes starts it, rather than with a minted Guid. GH-6531: a store that keys
    /// streams by a string (<paramref name="streamIdentity"/>) keys every stream nothing else names an identity for.
    /// </summary>
    internal static IReadOnlyCollection<string> StringKeyedStreams(EventModelDescriptor model, Func<TypeDescriptor, Type?> resolveType,
        JasperFx.Events.StreamIdentity? streamIdentity = null)
    {
        var aggregates = model.Aggregates.Select(x => x.Type)
            .Concat(model.Slices.SelectMany(x => x.StartsStream is { } started ? x.AggregateTypes.Append(started) : x.AggregateTypes));

        var keyed = new HashSet<string>(StringComparer.Ordinal);
        foreach (var aggregate in aggregates.DistinctBy(x => x.Name))
        {
            if (SliceScaffolder.StreamKeyOf(model, aggregate, resolveType, streamIdentity) == typeof(string)) keyed.Add(aggregate.Name);
        }

        return keyed;
    }

    /// <summary>
    /// The external systems the Event Model declares on any slice, inbound or outbound, by name in the model's order
    /// (7.2 rehearsal, F11).
    /// </summary>
    internal static IReadOnlyList<string> ExternalSystemsOf(EventModelDescriptor model)
        => model.Slices.SelectMany(x => x.ExternalSystems).Select(x => x.Name)
            .Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>
    /// GH-6621 (GH-6610): the views, by name, a View slice of the model projects from one stream -- declared
    /// <c>AsSingleStream()</c>, or not declared at all, the scaffold's own default -- so a skeleton reads each with
    /// <c>ThenSingleReadModel&lt;T&gt;()</c>, whatever its lifecycle.
    /// </summary>
    internal static IReadOnlyCollection<string> SingleStreamViews(EventModelDescriptor model)
        => model.Slices
            .Where(x => x.Pattern == SlicePattern.View && x.ViewProjection != ViewProjection.MultiStream)
            .SelectMany(x => x.ReadModelTypes)
            .Select(x => x.Name)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>One slice as the writer reads it, the scenarios it gets, and every type they name.</summary>
    internal sealed record Lowered(CuratedSlice Slice, IReadOnlyList<ScenarioModel> Scenarios, IReadOnlyList<TypeDescriptor> Types, string? Reason = null)
    {
        /// <summary>
        /// GH-6684: the scenarios, by name, for a declared refusal of a command only an automation issues, which records
        /// nothing rather than refusing, and the refusal each is for.
        /// </summary>
        public IReadOnlyDictionary<string, string> RefusalsRecordingNothing { get; init; } = new Dictionary<string, string>();
    }

    /// <summary>
    /// A declared slice as scenarios: one success scenario named for the slice, and for a command -- or the command an
    /// automation issues (GH-6672) -- one refusal scenario per declared reason, named for the reason, and one per model
    /// example that records nothing, named for the example. No scenarios, and why, for a slice with nothing to state.
    /// </summary>
    /// <param name="resolveType">
    /// GH-6672: the application's type behind a descriptor, so the values the model's examples give reach the
    /// specifications, each only where that type has the member and the value reads as the member's type.
    /// </param>
    internal static Lowered Lower(EventModelDescriptor model, EventModelSliceDescriptor slice, bool wolverineHttp,
        Func<TypeDescriptor, Type?>? resolveType = null)
    {
        // The scaffold's own reading of a slice that declares no pattern
        var pattern = slice.Pattern ?? (slice.ConsumedEvents.Count > 0 ? SlicePattern.Automation
            : slice.CommandType is not null ? SlicePattern.Command : (SlicePattern?)null);

        var curated = new CuratedSlice
        {
            Name = slice.Name,
            Pattern = pattern?.ToString(),
            Domain = slice.Domain,
            Chapter = slice.Chapter,
            Description = slice.Description,
            Command = slice.CommandType?.Name,
            Aggregates = slice.AggregateTypes.Select(x => x.Name).ToList(),
            StartsStream = slice.StartsStream?.Name,
            Events = slice.EmittedEvents.Select(x => x.Name).ToList(),
            Messages = slice.PublishedMessages.Select(x => x.Name).ToList(),
            ReadModels = slice.ReadModelTypes.Select(x => x.Name).ToList(),
            ConsumedEvents = slice.ConsumedEvents.Select(x => x.Name).ToList(),
            ReadsFrom = slice.ReadsFrom.Select(x => x.Name).ToList(),
            Dcb = slice.DeciderModel is not null || slice.Reads.Count > 0,
            RejectionReasons = slice.RejectionReasons.ToList(),
        };

        var types = new List<TypeDescriptor>();
        string named(TypeDescriptor type)
        {
            types.Add(type);
            return type.Name;
        }

        // GH-6684: the scenarios, by name, of a declared refusal that records nothing, and the refusal each is for
        var noOpRefusals = new Dictionary<string, string>(StringComparer.Ordinal);

        Lowered nothing(string reason) => new(curated, [], [], reason);
        Lowered some(params ScenarioModel[] scenarios) => new(curated, scenarios, types) { RefusalsRecordingNothing = noOpRefusals };

        ScenarioModel scenario(string name) => new(name) { Slice = slice.Name, Chapter = slice.Chapter, Pattern = curated.Pattern, Status = ScenarioStatus.Pending };

        // GH-6672: the model's examples on the slice -- LinksToSpecification(identity, body) -- and the values they give
        var examples = slice.Specifications.Where(x => x.Body is not null).ToList();

        // GH-6714: an automation's to-do-list example -- the read models it reads given as rows -- acts on the event the
        // automation reacts to, not on the command it issues, so it is specified on that event (toDoList below) and
        // never as one of the command's refusals or examples that record nothing
        bool actsOnTrigger(SpecificationBody body)
            => body.Act?.Subject is { } subject && slice.ConsumedEvents.Any(x => string.Equals(x.Name, subject, StringComparison.Ordinal));
        var toDoExamples = examples.Where(x => actsOnTrigger(x.Body!)).ToList();
        examples = examples.Except(toDoExamples).ToList();

        IReadOnlyDictionary<string, string> valuesOf(TypeDescriptor type, IReadOnlyDictionary<string, string>? values)
            => ExampleValues(curated, type, values, resolveType);

        // The act as the example states it: the same act, carrying the example's values for the message
        ScenarioAct actBy(ScenarioAct act, SpecificationBody? body, TypeDescriptor message)
        {
            if (body?.Act is not { } stated || !string.Equals(stated.Subject, message.Name, StringComparison.Ordinal)) return act;

            var values = valuesOf(message, stated.Values);
            if (values.Count == 0) return act;

            return act switch
            {
                HttpRequest http => http with { Values = values },
                MessageReceived received => received with { Values = values },
                MessagePublished published => published with { Values = values },
                _ => act
            };
        }

        // The example of a declared refusal: the first whose outcome is that refusal
        SpecificationBody? refusing(string reason)
            => examples.Select(x => x.Body!).FirstOrDefault(x => x.Outcomes.Any(o => o.Kind == SpecificationOutcomeKind.Refusal &&
                                                                                   string.Equals(o.Reason, reason, StringComparison.Ordinal)));

        // The examples in which the act succeeds and records nothing ("an item already removed is not archived")
        IEnumerable<SpecificationDescriptor> recordingNothing()
            => examples.Where(x => x.Body!.Outcomes.Count > 0 && x.Body.Outcomes.All(o => o.Kind == SpecificationOutcomeKind.NothingEmitted));

        // The examples in which the act records events and is refused nothing
        IEnumerable<SpecificationBody> succeeding()
            => examples.Select(x => x.Body!).Where(x => x.Outcomes.Any(o => o.Kind == SpecificationOutcomeKind.EventEmitted) &&
                                                         x.Outcomes.All(o => o.Kind is SpecificationOutcomeKind.EventEmitted or SpecificationOutcomeKind.MessageCaused));

        // What the example arranges, with its values; null when it names an event the model does not know
        IReadOnlyList<GivenEvent>? givenBy(SpecificationBody body) => exampleGiven(model, body, named, valuesOf);

        // The outcome's values, from the example's event of the same type
        EventEmitted valued(EventEmitted outcome, TypeDescriptor type, SpecificationBody? body)
            => body?.Outcomes.FirstOrDefault(o => o.Kind == SpecificationOutcomeKind.EventEmitted && o.Subject == type.Name) is { } stated &&
               valuesOf(type, stated.Values) is { Count: > 0 } values
                ? outcome with { Values = values }
                : outcome;

        // F5: for a slice declared StartsOrAppendsTo<T>(), the specification onto a stream that exists: arranged with the
        // slice's own events, and expecting the ones that do not create the stream (CartCreated is appended only once)
        // GH-6672: arranged from the model's example of it, with its values, when there is one
        ScenarioModel? appendingTo(IReadOnlyList<TypeDescriptor> emitted, ScenarioAct act, string? note,
            (SpecificationBody Body, IReadOnlyList<GivenEvent> Given)? example = null)
        {
            if (!slice.StartsOrAppends || slice.StartsStream is not { } stream || emitted.Count == 0) return null;

            var appended = emitted.Where(x => !SliceScaffolder.IsCreationEvent(x.Name, stream.Name)).ToList();
            var streamName = named(stream);
            return scenario($"{SliceScaffolder.IdentifierFor(slice.Name)} to an existing {stream.Name}") with
            {
                GivenEvents = example?.Given ?? emitted.Select(x => new GivenEvent(named(x), None) { Stream = streamName }).ToList(),
                Act = act,
                Outcomes = (appended.Count > 0 ? appended : emitted)
                    .Select(x => valued(new EventEmitted(named(x), None), x, example?.Body)).ToList(),
                Note = example is null ? join(note, $"TODO: the events the {stream.Name} stream already has; this specification appends to it") : note,
            };
        }

        // GH-6672: what the command's own handler decides -- each declared refusal, and each example in which it records
        // nothing -- for a command slice, and for the command an automation issues. Each is arranged from the model's
        // example of it, with the example's values, and acts on the command itself
        IEnumerable<ScenarioModel> refusalsAndNothing(TypeDescriptor command, ScenarioAct act, IReadOnlyList<GivenEvent> given,
            string? note, Func<string, string> unique)
        {
            // GH-6684: the command only an automation issues records nothing when a guard holds, as scaffold writes its
            // handler, so its refusal's specification expects no events rather than a refusal
            var recordsNothing = SliceScaffolder.RefusalRecordsNothing(model, slice);

            foreach (var reason in slice.RejectionReasons.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal))
            {
                var body = refusing(reason);
                var example = body is null ? null : givenBy(body);
                var name = unique(reason);
                if (recordsNothing) noOpRefusals[name] = reason;

                var why = recordsNothing
                    ? $"Only an automation issues {command.Name}, so \"{reason}\" records nothing rather than refusing"
                    : null;
                var stated = example is null ? join(note, "TODO: the events that make this refusal true") : note;
                yield return scenario(name) with
                {
                    GivenEvents = example ?? given,
                    Act = actBy(act, body, command),
                    Outcomes = recordsNothing ? [new NothingEmitted()] : [new Refusal(reason, RefusalKind.Refused, [])],
                    Note = why is null ? stated : stated is null ? why : join(why, stated),
                };
            }

            foreach (var nothingRecorded in recordingNothing())
            {
                var body = nothingRecorded.Body!;
                var example = givenBy(body);
                yield return scenario(unique(ScenarioOf(nothingRecorded))) with
                {
                    GivenEvents = example ?? given,
                    Act = actBy(act, body, command),
                    Outcomes = [new NothingEmitted()],
                    Note = example is null ? join(note, "TODO: the events that make the command record nothing") : note,
                };
            }
        }

        // GH-6714: an automation's to-do-list example as a specification: the read models it gives as rows arranged
        // directly (GivenReadModel), the event the automation reacts to as the act, with the example's values, and the
        // command it issues expected as sent -- or expected not to be, when the example records nothing. Null when it
        // names a read model, event or outcome the model does not know
        ScenarioModel? toDoList(SpecificationDescriptor example, TypeDescriptor issued, Func<string, string> unique)
        {
            var body = example.Body!;
            if (slice.ConsumedEvents.FirstOrDefault(x => x.Name == body.Act!.Subject) is not { } trigger) return null;

            var context = new List<ContextReadModel>();
            foreach (var row in body.Context)
            {
                if (TypesOf(model).FirstOrDefault(x => x.Name == row.ReadModel) is not { } readModel) return null;
                context.Add(row.Rows is { Count: > 0 } rows
                    ? new ContextReadModel(named(readModel), None) { Rows = rows.Select(x => valuesOf(readModel, x)).ToList() }
                    : new ContextReadModel(named(readModel), valuesOf(readModel, row.Values)));
            }

            var outcomes = new List<ScenarioOutcome>();
            foreach (var outcome in body.Outcomes)
            {
                switch (outcome.Kind)
                {
                    case SpecificationOutcomeKind.MessageCaused:
                        var message = issued.Name == outcome.Subject ? issued
                            : slice.PublishedMessages.FirstOrDefault(x => x.Name == outcome.Subject);
                        if (message is null) return null;
                        outcomes.Add(new MessageCaused(named(message), valuesOf(message, outcome.Values), Scheduled: outcome.Scheduled));
                        break;

                    case SpecificationOutcomeKind.EventEmitted:
                        if (slice.EmittedEvents.FirstOrDefault(x => x.Name == outcome.Subject) is not { } emitted) return null;
                        outcomes.Add(new EventEmitted(named(emitted), valuesOf(emitted, outcome.Values)));
                        break;

                    case SpecificationOutcomeKind.NothingEmitted:
                        outcomes.Add(new NothingEmitted());
                        break;

                    default:
                        return null;
                }
            }

            if (outcomes.Count == 0) outcomes.Add(new NothingEmitted());

            return scenario(unique(ScenarioOf(example))) with
            {
                GivenEvents = givenBy(body) ?? [],
                Context = context,
                Act = new MessageReceived(named(trigger), valuesOf(trigger, body.Act!.Values)),
                Outcomes = outcomes,
            };
        }

        switch (pattern)
        {
            case SlicePattern.Command:
            {
                if (slice.CommandType is not { } command) return nothing("the Command slice declares no command type, so there is no act to specify.");

                // What scaffold writes: an endpoint for an HTTP trigger where the application maps them, else a handler
                ScenarioAct act = SliceScaffolder.ScaffoldsHttp(slice.TriggerKind, wolverineHttp)
                    ? new HttpRequest("POST", SliceScaffolder.RouteFor(SliceScaffolder.IdentifierFor(slice.Name)), named(command), None)
                    : new MessageReceived(named(command), None);

                var against = slice.AggregateTypes
                    .Where(x => slice.StartsStream is null || !EventModelSliceDescriptor.SameType(x, slice.StartsStream))
                    .ToList();
                var (given, note) = curated.Dcb ? ([], null) : givenFor(model, slice, against, named);

                EventEmitted emittedOutcome(TypeDescriptor emitted)
                {
                    // The stream is said only where it decides the assertion: the one a pure stream start starts, and
                    // each stream's own events when the command decides against several
                    var stream = against.Count == 0 ? slice.StartsStream?.Name
                        : against.Count > 1 ? slice.StreamFor(emitted)?.Name
                        : null;
                    return new EventEmitted(named(emitted), None) { Stream = stream };
                }

                // GH-6621: one specification per outcome. An event that records a failure -- CartPublicationFailed -- is
                // an alternative to the success, never emitted beside it, so it gets a specification of its own
                var failures = slice.EmittedEvents.Where(x => IsFailureEvent(x.Name)).ToList();
                var successes = slice.EmittedEvents.Where(x => !failures.Contains(x)).ToList();
                if (successes.Count == 0) (successes, failures) = (failures, []);

                // GH-6672: the success specifications are arranged from the model's examples of a success, with their
                // values. A slice that starts its stream or appends to it has two: the example that arranges nothing on
                // its stream starts it, and the one that does appends to it
                var examplesOfSuccess = succeeding().Select(x => (Body: x, Given: givenBy(x))).Where(x => x.Given is not null)
                    .Select(x => (x.Body, Given: x.Given!)).ToList();
                (SpecificationBody Body, IReadOnlyList<GivenEvent> Given)? starting = null, appending = null;
                if (slice.StartsOrAppends && slice.StartsStream is { } ownStream)
                {
                    bool onOwnStream((SpecificationBody Body, IReadOnlyList<GivenEvent> Given) x) => x.Given.Any(g => g.Stream == ownStream.Name);
                    if (examplesOfSuccess.FirstOrDefault(x => !onOwnStream(x)) is { Body: not null } first) starting = first;
                    if (examplesOfSuccess.FirstOrDefault(onOwnStream) is { Body: not null } existing) appending = existing;
                }
                else if (examplesOfSuccess.Count > 0)
                {
                    starting = examplesOfSuccess[0];
                }

                var outcomes = new List<ScenarioOutcome>();
                outcomes.AddRange(successes.Select(x => valued(emittedOutcome(x), x, starting?.Body)));
                outcomes.AddRange(slice.PublishedMessages.Select(x => new MessageCaused(named(x), None, Scheduled: false)));
                if (outcomes.Count == 0) outcomes.Add(new NothingEmitted());

                foreach (var aggregate in against.Concat(slice.StartsStream is { } started && against.Count == 0 ? [started] : [])) named(aggregate);

                var all = new List<ScenarioModel>
                {
                    scenario(slice.Name) with
                    {
                        GivenEvents = starting?.Given ?? given, Act = actBy(act, starting?.Body, command), Outcomes = outcomes, Note = note
                    }
                };

                var methods = new HashSet<string>(StringComparer.Ordinal) { EmlangSpecWriter.MethodName(slice.Name) };
                string unique(string name)
                {
                    var candidate = name;
                    for (var i = 2; !methods.Add(EmlangSpecWriter.MethodName(candidate)); i++) candidate = $"{name} {i}";
                    return candidate;
                }

                foreach (var failure in failures)
                {
                    all.Add(scenario(unique(SliceScaffolder.IdentifierFor(failure.Name))) with
                    {
                        GivenEvents = given,
                        Act = act,
                        Outcomes = [emittedOutcome(failure)],
                        Note = join(note, $"TODO: what makes {slice.Name} record {failure.Name} rather than succeed"),
                    });
                }

                // 7.2 rehearsal, F5 (jasperfx#1430): a slice that starts its stream or appends to it is specified both ways.
                // The specification above starts the stream; this one acts on a stream that exists already
                if (appendingTo(successes, actBy(act, appending?.Body, command), note, appending) is { } onto)
                {
                    all.Add(onto with { Name = unique(onto.Name) });
                }

                // One per declared refusal, named for its reason; a name two reasons share is numbered. GH-6621: arranged
                // from the model's example of that refusal when it has one, else a TODO for the events that make it true.
                // GH-6672: and one per example that records nothing, named for the example
                all.AddRange(refusalsAndNothing(command, act, given, note, unique));

                return some(all.ToArray());
            }

            case SlicePattern.Translation:
            {
                // GH-6621 (GH-6610): as scaffold writes it, a message handler of the external message; the message is
                // published by the external system, so the act is WhenPublished
                if ((slice.CommandType ?? slice.ConsumedEvents.FirstOrDefault()) is not { } message)
                {
                    return nothing("the Translation slice declares no message it takes in, so there is no act to specify.");
                }

                // 7.2 rehearsal, F12: as for a command, the stream the translation starts is not one to arrange. Counting it
                // arranged the events of another slice that starts the same stream -- the inventory report's specification
                // was given the pricing report's PriceChanged -- for a slice whose handler starts the stream itself
                var against = slice.AggregateTypes
                    .Where(x => slice.StartsStream is null || !EventModelSliceDescriptor.SameType(x, slice.StartsStream))
                    .ToList();
                var (given, note) = givenFor(model, slice, against, named);

                // GH-6649 (GH-6648): a translation the scaffold writes to append with Storage.AppendEvents<T> loads nothing,
                // and the append starts the stream when it is missing, so a stream nothing starts is no TODO to arrange
                if (SliceScaffolder.AppendsWithoutLoading(slice) && given.Count == 0) note = null;
                foreach (var aggregate in against.Concat(slice.StartsStream is { } started && against.Count == 0 ? [started] : [])) named(aggregate);

                var outcomes = new List<ScenarioOutcome>();
                outcomes.AddRange(slice.EmittedEvents.Select(x => new EventEmitted(named(x), None) { Stream = against.Count == 0 ? slice.StartsStream?.Name : null }));
                outcomes.AddRange(slice.PublishedMessages.Select(x => new MessageCaused(named(x), None, Scheduled: false)));
                if (outcomes.Count == 0) outcomes.Add(new NothingEmitted());

                var published = new MessagePublished(named(message), None);
                var translated = scenario(slice.Name) with
                {
                    GivenEvents = given,
                    Act = published,
                    Outcomes = outcomes,
                    Note = note,
                };

                // F5: the first report about a product starts its stream, a later one appends to it
                return appendingTo(slice.EmittedEvents, published, note) is { } appending
                    ? some(translated, appending)
                    : some(translated);
            }

            case SlicePattern.Automation:
            {
                // The event it reacts to, else the command the job scheduler fires it with: what scaffold handles
                if ((slice.ConsumedEvents.FirstOrDefault() ?? slice.CommandType) is not { } trigger)
                {
                    return nothing("the automation declares no event it reacts to, so there is no act to specify.");
                }

                var others = slice.ConsumedEvents.Skip(1).Select(x => x.Name).ToList();
                var alsoReacts = others.Count == 0 ? null : $"TODO: the slice also reacts to {string.Join(", ", others)}; each wants a specification of its own";

                // GH-6602: an automation that hands its decision to a command of its own, as scaffold writes it: the
                // event's handler issues the command, whose handler appends the events. So the act is the event, the
                // command is what it caused (ThenMessageSent), and the events are read from the act's cascade
                // (ThenCaused) -- the shape write-specs gives a board's automation (GH-6004)
                if (SliceScaffolder.HandsItsDecisionToACommand(slice) && slice.CommandType is { } issued)
                {
                    named(trigger);
                    curated.Trigger = new CuratedTrigger { Kind = nameof(TriggerKind.MessageHandler), Label = trigger.Name };

                    // GH-6621: one specification per outcome, a failure event apart from the success
                    var failures = slice.EmittedEvents.Where(x => IsFailureEvent(x.Name)).ToList();
                    var successes = slice.EmittedEvents.Where(x => !failures.Contains(x)).ToList();
                    if (successes.Count == 0) (successes, failures) = (failures, []);

                    var caused = new List<ScenarioOutcome>();
                    caused.AddRange(successes.Select(x => new EventEmitted(named(x), None)));
                    caused.AddRange(slice.PublishedMessages.Select(x => new MessageCaused(named(x), None, Scheduled: false)));

                    var automations = new List<ScenarioModel>
                    {
                        scenario(slice.Name) with { Act = new MessageReceived(named(issued), None), Outcomes = caused, Note = alsoReacts }
                    };

                    automations.AddRange(failures.Select(failure => scenario(SliceScaffolder.IdentifierFor(failure.Name)) with
                    {
                        Act = new MessageReceived(named(issued), None),
                        Outcomes = [new EventEmitted(named(failure), None)],
                        Note = join(alsoReacts, $"TODO: what makes {issued.Name} record {failure.Name} rather than succeed"),
                    }));

                    // GH-6672: what the command's own handler decides -- each declared refusal, and each example in which
                    // it records nothing -- is specified on the command, as a command slice's would be: the trigger's
                    // handler may never issue the command for such a case, so its cascade says nothing about it
                    var methods = new HashSet<string>(automations.Select(x => EmlangSpecWriter.MethodName(x.Name)), StringComparer.Ordinal);
                    string unique(string name)
                    {
                        var candidate = name;
                        for (var i = 2; !methods.Add(EmlangSpecWriter.MethodName(candidate)); i++) candidate = $"{name} {i}";
                        return candidate;
                    }

                    var against = slice.AggregateTypes
                        .Where(x => slice.StartsStream is null || !EventModelSliceDescriptor.SameType(x, slice.StartsStream))
                        .ToList();
                    var (given, note) = curated.Dcb ? ([], null) : givenFor(model, slice, against, named);
                    foreach (var aggregate in against) named(aggregate);

                    automations.AddRange(refusalsAndNothing(issued, new MessageReceived(named(issued), None), given, note, unique));

                    // GH-6714: and each to-do-list example on the event the automation reacts to, as the example states it
                    foreach (var toDo in toDoExamples)
                    {
                        if (toDoList(toDo, issued, unique) is { } specified) automations.Add(specified);
                    }

                    return some(automations.ToArray());
                }

                var outcomes = new List<ScenarioOutcome>();
                outcomes.AddRange(slice.EmittedEvents.Select(x => new EventEmitted(named(x), None)));
                outcomes.AddRange(slice.PublishedMessages.Select(x => new MessageCaused(named(x), None, Scheduled: false)));

                return some(scenario(slice.Name) with
                {
                    Act = new MessageReceived(named(trigger), None),
                    Outcomes = outcomes,
                    Note = alsoReacts,
                });
            }

            case SlicePattern.View:
            {
                if (slice.ReadModelTypes.Count == 0) return nothing("the View slice declares no read model, so there is nothing to expect.");

                var given = viewGiven(model, slice, named);

                return some(scenario(slice.Name) with
                {
                    GivenEvents = given,
                    Outcomes = slice.ReadModelTypes
                        .Select(x => (ScenarioOutcome)new ReadModelOutcome(named(x), ReadModelShape.Single, MatchMode.Subset, None))
                        .ToList(),
                });
            }

            case SlicePattern.Query:
            {
                if (slice.ReadsFrom.Count == 0) return nothing("the Query slice declares nothing it reads, so there is nothing to ask for.");

                var read = slice.ReadsFrom[0];
                var aggregate = model.Slices.Any(s => s.AggregateTypes.Concat(s.StartsStream is { } started ? [started] : [])
                    .Any(x => EventModelSliceDescriptor.SameType(x, read)));
                var (given, note) = aggregate ? givenFor(model, slice, [read], named) : ([], null);

                // GH-6621: a view the model projects is read off the stream its events arranged, so the route addresses that
                // stream's id rather than a default
                if (!aggregate && model.Slices.FirstOrDefault(x => x.Pattern == SlicePattern.View &&
                                                                   x.ReadModelTypes.Any(v => EventModelSliceDescriptor.SameType(v, read))) is { } view)
                {
                    given = viewGiven(model, view, named);
                }

                if (SliceScaffolder.ScaffoldsHttp(slice.TriggerKind, wolverineHttp))
                {
                    // The route scaffold gives the GET: the slice's own (on its trigger, or as its name, GH-6370),
                    // else /api/{read-model}/{id}
                    var route = SliceScaffolder.QueryRouteFor(slice)!;

                    return some(scenario(slice.Name) with
                    {
                        GivenEvents = given,
                        Act = new HttpRequest("GET", route, named(read), None),
                        Note = join(note, "TODO: what the response holds"),
                    });
                }

                // The query message scaffold's handler answers: the declared one, else one named for the slice
                var identifier = SliceScaffolder.IdentifierFor(slice.Name);
                var queryName = slice.ReadsFrom.Any(x => x.Name == identifier) ? "Get" + identifier : identifier;
                var query = slice.CommandType ?? new TypeDescriptor(queryName, queryName, string.Empty);
                named(read);

                // The stub is usually named for the slice, and a slice a type is named for binds by that type
                curated.Command = query.Name;

                return some(scenario(slice.Name) with
                {
                    GivenEvents = given,
                    Act = new MessageReceived(named(query), None),
                    Note = join(note, $"TODO: what the {read.Name} the query answers with holds"),
                });
            }

            default:
                return nothing(pattern is null
                    ? "the slice declares no pattern, command or trigger, so there is nothing to specify."
                    : $"{pattern} slices get no pending specification.");
        }
    }

    private static string? join(string? first, string second) => first is null ? second : first + "\n" + second;

    /// <summary>Every type the model names, on any slice or as an aggregate.</summary>
    internal static IEnumerable<TypeDescriptor> TypesOf(EventModelDescriptor model)
        => model.Aggregates.Select(x => x.Type).Concat(model.Slices.SelectMany(slice =>
                new[] { slice.CommandType, slice.StartsStream, slice.DeciderModel }.OfType<TypeDescriptor>()
                    .Concat(slice.AggregateTypes).Concat(slice.ReadModelTypes).Concat(slice.EmittedEvents)
                    .Concat(slice.PublishedMessages).Concat(slice.ConsumedEvents).Concat(slice.ReadsFrom)))
            .DistinctBy(x => x.Name);

    /// <summary>GH-6621. Whether an event records that the slice failed -- <c>CartPublicationFailed</c> -- rather than succeeded.</summary>
    internal static bool IsFailureEvent(string name) => SliceScaffolder.IsFailureEvent(name);

    /// <summary>
    /// The events a View slice folds, as givens: each on the stream the model says it is stored on, whatever starts a
    /// stream first.
    /// </summary>
    private static IReadOnlyList<GivenEvent> viewGiven(EventModelDescriptor model, EventModelSliceDescriptor view, Func<TypeDescriptor, string> named)
        => view.ConsumedEvents
            .Select(x => (Event: x, Stream: streamOf(model, x), Starts: model.Slices.Any(s => s.StartsStream is not null && emits(s, x))))
            .OrderByDescending(x => x.Starts)
            .Select(x => new GivenEvent(named(x.Event), None) { Stream = x.Stream is null ? null : named(x.Stream) })
            .ToList();

    /// <summary>
    /// GH-6621. The givens of one of the model's examples on a slice (a specification body), each on the stream the model
    /// stores it on. GH-6672: with the values the example gives, where <paramref name="values"/> keeps them. Empty for an
    /// example that arranges nothing; null for one that names an event the model does not know.
    /// </summary>
    private static IReadOnlyList<GivenEvent>? exampleGiven(EventModelDescriptor model, SpecificationBody example,
        Func<TypeDescriptor, string> named, Func<TypeDescriptor, IReadOnlyDictionary<string, string>?, IReadOnlyDictionary<string, string>> values)
    {
        var events = model.Slices.SelectMany(x => x.EmittedEvents.Concat(x.ConsumedEvents)).ToList();
        var given = new List<GivenEvent>();
        foreach (var arranged in example.GivenEvents)
        {
            if (events.FirstOrDefault(x => x.Name == arranged.Event) is not { } type) return null;

            var stream = arranged.Stream is { Length: > 0 } declared
                ? model.Slices.SelectMany(x => x.AggregateTypes.Concat(x.StartsStream is { } s ? [s] : [])).FirstOrDefault(x => x.Name == declared)
                : streamOf(model, type);
            given.Add(new GivenEvent(named(type), values(type, arranged.Values)) { Stream = stream is null ? null : named(stream) });
        }

        return given;
    }

    /// <summary>GH-6672. The scenario an example's <c>{Feature}/{Scenario}</c> identity names.</summary>
    internal static string ScenarioOf(SpecificationDescriptor example)
        => example.Scenario is { Length: > 0 } scenario ? scenario
            : example.Identity.IndexOf('/') is var slash and >= 0 ? example.Identity[(slash + 1)..] : example.Identity;

    /// <summary>
    /// GH-6672. The values a model example gives <paramref name="type"/> that a specification can state: each member the
    /// application's type has, of a type the writer renders, whose value reads as that type. Each is recorded on
    /// <paramref name="curated"/> as the member's field, so the writer types it as the application declares it. None for a
    /// type the application does not have yet: what the scaffold is about to write is not read for its members.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2070", Justification = "Design-time scaffold: the application's own types, read to write code against them.")]
    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "Design-time scaffold: the application's own types, read to write code against them.")]
    internal static IReadOnlyDictionary<string, string> ExampleValues(CuratedSlice curated, TypeDescriptor type,
        IReadOnlyDictionary<string, string>? values, Func<TypeDescriptor, Type?>? resolveType)
    {
        if (values is null || values.Count == 0 || resolveType?.Invoke(type) is not { } clr) return None;

        var kept = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (field, value) in values)
        {
            var member = CSharpModelWriter.Identifiers.Sanitize(EmlangImport.PascalName(field));
            var memberType = clr.GetProperty(member)?.PropertyType ?? clr.GetField(member)?.FieldType;
            if (memberType is null || sketchOf(memberType) is not { } sketch || !reads(sketch, value)) continue;

            if (!curated.Elements.TryGetValue(type.Name, out var element)) curated.Elements[type.Name] = element = new CuratedElement();
            element.Fields[member] = sketch;
            kept[field] = value;
        }

        return kept;
    }

    // The member types the writer renders a value of, by the name its field sketches use
    private static string? sketchOf(Type type)
    {
        var underlying = Nullable.GetUnderlyingType(type) ?? type;
        return underlying == typeof(Guid) ? "Guid"
            : underlying == typeof(string) ? "string"
            : underlying == typeof(int) ? "int"
            : underlying == typeof(long) ? "long"
            : underlying == typeof(bool) ? "bool"
            : underlying == typeof(decimal) ? "decimal"
            : underlying == typeof(double) ? "double"
            : underlying == typeof(DateTimeOffset) ? "DateTimeOffset"
            : underlying == typeof(DateOnly) ? "DateOnly"
            // GH-6714: written as constructors, like DateOnly and DateTimeOffset
            : underlying == typeof(DateTime) ? "DateTime"
            : underlying == typeof(TimeOnly) ? "TimeOnly"
            : underlying == typeof(TimeSpan) ? "TimeSpan"
            : null;
    }

    // Whether the text is a value of the type: a Guid member takes any text, which names an identity the spec mints
    private static bool reads(string sketch, string value)
    {
        var text = value.Trim();
        var invariant = System.Globalization.CultureInfo.InvariantCulture;
        return sketch switch
        {
            "Guid" or "string" => true,
            "int" => int.TryParse(text, System.Globalization.NumberStyles.Integer, invariant, out _),
            "long" => long.TryParse(text, System.Globalization.NumberStyles.Integer, invariant, out _),
            "bool" => bool.TryParse(text, out _),
            "decimal" => decimal.TryParse(text, System.Globalization.NumberStyles.Number, invariant, out _),
            "double" => double.TryParse(text, System.Globalization.NumberStyles.Float, invariant, out _),
            "DateTimeOffset" => DateTimeOffset.TryParse(text, invariant, System.Globalization.DateTimeStyles.None, out _),
            "DateOnly" => DateOnly.TryParse(text, invariant, out _),
            "DateTime" => DateTime.TryParse(text, invariant, System.Globalization.DateTimeStyles.None, out _),
            "TimeOnly" => TimeOnly.TryParse(text, invariant, out _),
            "TimeSpan" => TimeSpan.TryParse(text, invariant, out _),
            _ => false
        };
    }

    private static bool emits(EventModelSliceDescriptor slice, TypeDescriptor @event)
        => slice.EmittedEvents.Any(x => EventModelSliceDescriptor.SameType(x, @event));

    /// <summary>
    /// The events a stream the slice decides against has already recorded, as far as the model says: what the slices
    /// that start that aggregate's stream emit onto it. A stream nothing in the model starts is said in a note.
    /// </summary>
    private static (IReadOnlyList<GivenEvent> Given, string? Note) givenFor(EventModelDescriptor model, EventModelSliceDescriptor slice,
        IReadOnlyList<TypeDescriptor> aggregates, Func<TypeDescriptor, string> named)
    {
        var given = new List<GivenEvent>();
        var notes = new List<string>();

        foreach (var aggregate in aggregates)
        {
            var starting = model.Slices
                .Where(x => !ReferenceEquals(x, slice) && x.StartsStream is { } started && EventModelSliceDescriptor.SameType(started, aggregate))
                .SelectMany(x => x.EmittedEvents.Where(e => x.StreamFor(e) is not { } on || EventModelSliceDescriptor.SameType(on, aggregate)))
                .Where(x => !given.Any(g => g.Event == x.Name))
                .ToList();

            if (starting.Count == 0)
            {
                // GH-6621: stream starts are never inferred. The slice likeliest to start the stream is named, and when it
                // is this one, the declaration it lacks is what the TODO says
                var name = aggregate.Name;
                notes.Add(SliceScaffolder.LikelyStreamStart(model, aggregate) switch
                {
                    { } likely when ReferenceEquals(likely.Slice, slice) =>
                        $"TODO: {slice.Name} emits {likely.Event.Name}: if it starts the {name} stream, declare .StartsStream<{name}>() on it and scaffold again; else arrange the {name}'s events here",
                    { } likely =>
                        $"TODO: arrange the events the {name} stream already has; no slice declares .StartsStream<{name}>() ('{likely.Slice.Name}' likely starts it)",
                    _ => $"TODO: arrange the events the {name} stream already has; no slice declares .StartsStream<{name}>()"
                });
                continue;
            }

            var stream = named(aggregate);
            given.AddRange(starting.Select(x => new GivenEvent(named(x), None) { Stream = stream }));
        }

        return (given, notes.Count == 0 ? null : string.Join("\n", notes));
    }

    /// <summary>The one aggregate whose stream the model stores an event on, when it says: a declared lane, a stream start, a sole aggregate.</summary>
    private static TypeDescriptor? streamOf(EventModelDescriptor model, TypeDescriptor @event)
    {
        var streams = model.Slices
            .Where(x => emits(x, @event))
            .Select(x => x.StreamFor(@event) ?? x.StartsStream ?? (x.AggregateTypes.Count == 1 ? x.AggregateTypes[0] : null))
            .OfType<TypeDescriptor>()
            .ToList();

        return streams.Count > 0 && streams.All(x => EventModelSliceDescriptor.SameType(x, streams[0])) ? streams[0] : null;
    }

    /// <summary>
    /// The types a specification may name: ones that exist in the application, and ones a file the scaffold planned
    /// declares. Each one used gives its namespace to the spec project's global usings.
    /// </summary>
    private sealed class KnownTypes
    {
        private static readonly Regex Declaration = new(@"\b(?:class|record|struct|interface)\s+(?:class\s+|struct\s+)?(\w+)", RegexOptions.Compiled);
        private static readonly Regex FileNamespace = new(@"^\s*namespace\s+([\w.]+)\s*;", RegexOptions.Compiled | RegexOptions.Multiline);

        private readonly Func<TypeDescriptor, Type?> _resolve;
        private readonly Dictionary<string, string?> _planned = new(StringComparer.Ordinal);
        private readonly SortedSet<string> _namespaces = new(StringComparer.Ordinal);

        // GH-6666: every namespace the scaffold's own files are in
        private readonly HashSet<string> _plannedNamespaces = new(StringComparer.Ordinal);

        public KnownTypes(PendingSpecRequest request)
        {
            _resolve = request.ResolveType;

            foreach (var file in request.Plan.Files)
            {
                // A new file says its namespace; a class appended to a file lands in the one the plan names
                var ns = file.InsertInto is not null ? null
                    : FileNamespace.Match(file.Code) is { Success: true } declared ? declared.Groups[1].Value
                    : file.Namespace;
                if (ns is { Length: > 0 }) _plannedNamespaces.Add(ns);

                foreach (Match type in Declaration.Matches(file.Code)) _planned.TryAdd(type.Groups[1].Value, ns);
            }
        }

        /// <summary>
        /// GH-6666. The type names the specifications may write, each with the namespace it is declared in, and every
        /// namespace the spec project compiles against as far as the scaffold knows: the application's -- its root, its
        /// chapters', its types' -- and the spec project's own.
        /// </summary>
        public ShadowedTypeNames Shadowing(EventModelDescriptor model, string rootNamespace, string specsNamespace, IReadOnlyList<GeneratedFile> specs)
        {
            var types = new Dictionary<string, string>(StringComparer.Ordinal);
            var namespaces = new List<string> { rootNamespace, specsNamespace };
            namespaces.AddRange(_plannedNamespaces);

            foreach (var type in TypesOf(model))
            {
                if (_resolve(type) is not { IsNested: false, IsGenericType: false } real) continue;

                types.TryAdd(real.Name, real.Namespace ?? "");
                if (real.Namespace is { Length: > 0 } ns) namespaces.Add(ns);
            }

            foreach (var (name, ns) in _planned)
            {
                if (ns is not null) types.TryAdd(name, ns);
            }

            // The spec project's own: the fixture and base classes of TestSupport.cs, and every chapter's namespace
            foreach (var file in specs)
            {
                if (FileNamespace.Match(file.Content) is not { Success: true } declared) continue;

                var ns = declared.Groups[1].Value;
                namespaces.Add(ns);
                foreach (Match type in Declaration.Matches(file.Content)) types.TryAdd(type.Groups[1].Value, ns);
            }

            return new ShadowedTypeNames(types, namespaces);
        }

        public IReadOnlyList<string> Namespaces => _namespaces.ToList();

        /// <summary>GH-6685: every type a file the scaffold planned declares.</summary>
        public IEnumerable<string> PlannedNames => _planned.Keys;

        // The writer names a type by its sanitized name, so one that would not survive that cannot be named
        public bool Has(TypeDescriptor type)
            => EmlangSpecWriter.TypeName(type.Name) == type.Name && (_resolve(type) is not null || _planned.ContainsKey(type.Name));

        public void Use(TypeDescriptor type)
        {
            var ns = _resolve(type) is { } existing ? existing.Namespace : _planned.GetValueOrDefault(type.Name);
            if (ns is { Length: > 0 }) _namespaces.Add(ns);
        }
    }
}
