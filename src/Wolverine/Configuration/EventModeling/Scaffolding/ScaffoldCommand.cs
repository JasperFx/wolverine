using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Text.RegularExpressions;
using JasperFx.CodeGeneration;
using JasperFx.CommandLine;
using JasperFx.Core;
using JasperFx.Descriptors;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace Wolverine.Configuration.EventModeling.Scaffolding;

public class ScaffoldInput : NetCoreInput
{
    [Description("Directory the skeletons are written under, in Features/<Chapter>/ as critterstack import-event-model lays them out; defaults to the current directory")]
    [FlagAlias("output", 'o')]
    public string? OutputFlag { get; set; }

    [Description("Root namespace of the scaffolded code; defaults to the application assembly's name. A slice with a chapter goes in <root>.<Chapter>")]
    [FlagAlias("namespace", 'n')]
    public string? NamespaceFlag { get; set; }

    // GH-6421. Long form only: -n is --namespace
    [Description("Which of the application's Event Models to scaffold, when it hosts more than one")]
    [FlagAlias("name", true)]
    public string? NameFlag { get; set; }

    [Description("Report what would be written without writing anything")]
    [FlagAlias("dry-run", 'd')]
    public bool DryRunFlag { get; set; }

    [Description("Write the plan to stdout as JSON -- every file, and every notice with a stable code -- for tooling such as critterstack, instead of the text report")]
    [FlagAlias("json")]
    public bool JsonFlag { get; set; }

    [Description("Give every aggregate a strong-typed identity -- public readonly record struct OrderId(Guid Value) -- unless the Event Model declares its identity with IdentifiedBy<TId>() or the aggregate class already has one")]
    [FlagAlias("strong-typed-ids")]
    public bool StrongTypedIdsFlag { get; set; }

    [Description("Also write one pending WolverineFx.Bobcat specification for every declared-only slice, and one per refusal it declares with Refuses(\"...\"), into the spec project. Needs the WolverineFx.Bobcat.EventModel package")]
    [FlagAlias("pending-specs", true)]
    public bool PendingSpecsFlag { get; set; }

    [Description("With --pending-specs: the directory the specification files are written to; defaults to a sibling of --output named for the spec namespace, e.g. ../MyApp.Specs")]
    [FlagAlias("specs-out", true)]
    public string? SpecsOutFlag { get; set; }

    [Description("With --pending-specs: root namespace of the specifications, which should be the spec project's name; defaults to '<namespace>.Specs'. Each chapter folder adds a segment")]
    [FlagAlias("specs-namespace", true)]
    public string? SpecsNamespaceFlag { get; set; }

    [Description("The shape of the aggregates and views the scaffold declares itself: 'mutable' (the default) for classes with void Apply methods, or 'immutable' for records built by a static Create and folded by Apply methods that return a new instance with a with expression. Overrides the application's ScaffoldDocuments assembly attribute")]
    [FlagAlias("documents", true)]
    public string? DocumentsFlag { get; set; }
}

/// <summary>
///     <c>dotnet run -- scaffold [--output &lt;dir&gt;] [--namespace &lt;root&gt;] [--dry-run]</c>: write an
///     implementation skeleton for every Event Model slice that is declared but not yet implemented
///     (GH-4832). The host is built but never started, exactly as for <see cref="EventModelCommand" />, so the
///     declared model and Wolverine's derived chains are assembled and the slices with no code behind them
///     found — which only the application itself can answer.
/// </summary>
/// <remarks>
///     The report is one line per slice, aggregate or view, written so an agent can act on it: <c>WROTE</c>
///     and <c>EXISTS</c> name the file; <c>EDIT</c> names an existing aggregate or view stub, the file it is
///     declared in, and the exact <c>Apply</c> methods to add to it; <c>UNKNOWN</c> names a slice whose trigger
///     neither the declaration nor the code reveals. See <see cref="SliceScaffolder" /> for the rules.
///     <para>
///         <c>--pending-specs</c> (GH-6009) is opt-in: it also writes one pending WolverineFx.Bobcat specification
///         per declared-only slice and one per refusal the slice declares, through the
///         <see cref="IPendingSpecScaffolder" /> the WolverineFx.Bobcat.EventModel package brings. Without the
///         flag nothing about the command changes, and without that package the flag is refused before anything
///         is written.
///     </para>
/// </remarks>
[Description("Write implementation skeletons for the Event Model slices that are declared but have no code yet",
    Name = "scaffold")]
public class ScaffoldCommand : JasperFxAsyncCommand<ScaffoldInput>
{
    public ScaffoldCommand()
    {
        Usage("Scaffold every declared-only slice into the current directory");
    }

    public override Task<bool> Execute(ScaffoldInput input)
    {
        // GH-6612: with --json, standard output carries the JSON alone. Everything the host writes while it is built --
        // its console logging, Wolverine's discovery, the application's own Console.WriteLine -- goes to standard error
        return input.JsonFlag
            ? StandardOutputExport.OnStandardErrorAsync((stdout, routeLogging) => execute(input, stdout, routeLogging))
            : execute(input, Console.Out, _ => null);
    }

    private static async Task<bool> execute(ScaffoldInput input, TextWriter stdout, Func<IHost, IDisposable?> routeLogging)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;

        try
        {
            using var host = input.BuildHost();
            using var routed = routeLogging(host);

            // Not started: resolving the code file collections compiles the handler graph, as event-model does
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var set = await WolverineEventModelExport.AssembleSetAsync(host.Services);

            EventModelDescriptor model;
            if (input.NameFlag.IsNotEmpty())
            {
                if (set.Find(input.NameFlag!) is not { } selected)
                {
                    Console.WriteLine($"This application hosts no Event Model named '{input.NameFlag}'. It hosts {string.Join(", ", set.Models.Select(x => $"'{x.Name}'"))}.");
                    return false;
                }

                model = selected;
            }
            else if (set.Sole is { } sole)
            {
                model = sole;
            }
            else if (set.Models.Count == 0)
            {
                Console.WriteLine("This application hosts no Event Model, so there is nothing to scaffold.");
                return true;
            }
            else
            {
                Console.WriteLine($"This application hosts {set.Models.Count} Event Models ({string.Join(", ", set.Models.Select(x => $"'{x.Name}'"))}). Pass --name to scaffold one of them.");
                return false;
            }

            // GH-6009: asked for before anything is written, so a missing package writes nothing at all
            IPendingSpecScaffolder? pendingSpecs = null;
            if (input.PendingSpecsFlag)
            {
                pendingSpecs = PendingSpecScaffolders.Find(host.Services);
                if (pendingSpecs is null)
                {
                    Console.WriteLine(
                        $"--pending-specs needs the {PendingSpecScaffolders.BobcatEventModelPackage} package, which writes the specifications. " +
                        "Reference it in this application and run the scaffold again. Nothing was written.");
                    return false;
                }
            }
            else if (input.SpecsOutFlag.IsNotEmpty() || input.SpecsNamespaceFlag.IsNotEmpty())
            {
                Console.WriteLine("--specs-out and --specs-namespace say where --pending-specs writes; pass --pending-specs with them. Nothing was written.");
                return false;
            }

            var options = host.Services.GetRequiredService<WolverineOptions>();

            // GH-6649: --documents, else the application's [assembly: ScaffoldDocuments(...)], else mutable
            ScaffoldDocuments? documents = null;
            if (input.DocumentsFlag.IsNotEmpty())
            {
                if (!Enum.TryParse<ScaffoldDocuments>(input.DocumentsFlag, ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
                {
                    Console.WriteLine($"--documents takes 'mutable' or 'immutable', not '{input.DocumentsFlag}'. Nothing was written.");
                    return false;
                }

                documents = parsed;
            }
            else
            {
                documents = options.ApplicationAssembly?.GetCustomAttribute<ScaffoldDocumentsAttribute>()?.Documents;
            }

            var eventStore = EventStoreOf(host.Services);

            var output =(input.OutputFlag.IsNotEmpty() ? input.OutputFlag! : Directory.GetCurrentDirectory()).ToFullPath();
            var rootNamespace = input.NamespaceFlag.IsNotEmpty()
                ? input.NamespaceFlag!
                : options.ApplicationAssembly?.GetName().Name ?? "App";
            var resolveType = TypeResolver.For(options, model);
            var wolverineHttp = await mapsWolverineHttpEndpointsAsync(host.Services);
            var streamIdentity = StreamIdentityOf(host.Services);

            var findSourceFile = SourceFiles.Finder(Directory.GetCurrentDirectory());
            var plan = SliceScaffolder.Plan(model, new SliceScaffoldOptions
            {
                RootNamespace = rootNamespace,
                ResolveType = resolveType,
                FileExists = path => File.Exists(Path.Combine(output, path)),
                FindSourceFile = findSourceFile,
                // GH-6611: the source finder reports paths from the current directory; new files are written under --output
                FolderFor = type => findSourceFile(type) is { } file
                    ? Path.GetRelativePath(output, Path.GetDirectoryName(Path.GetFullPath(file)) ?? output)
                    : null,
                ImplicitUsings = ImplicitUsingsIn(Directory.GetCurrentDirectory()),
                MultiStreamProjectionBase = multiStreamProjectionBaseOf(host.Services),
                WolverineHttp = wolverineHttp,
                StrongTypedIds = input.StrongTypedIdsFlag,
                RegisteredTagTypes = RegisteredTagTypesOf(host.Services),
                StreamIdentity = streamIdentity,
                ForwardsEventsOnCommit = ForwardsEventsOnCommitOf(host.Services),
                Documents = documents,
                EventStore = eventStore,
                StoreAspNetCoreReferenced = eventStore is null ? null : StoreAspNetCoreReferenced(eventStore),
                ProjectionsNamingNoDocument = await ProjectionsNamingNoDocumentAsync(host.Services, model),
                // GH-6748: a DCB decider in another assembly still needs [BoundaryAggregate]
                ApplicationAssembly = options.ApplicationAssembly
            });

            // What only writing the files finds out, reported like any other notice
            var found = new List<ScaffoldNotice>();

            if (!input.DryRunFlag)
            {
                foreach (var file in plan.Files)
                {
                    if (file.InsertInto is not null)
                    {
                        // GH-4898: the missing Apply methods go into the existing aggregate or view
                        var target = Path.Combine(Directory.GetCurrentDirectory(), file.RelativePath);
                        var inserted = SliceScaffolder.InsertInto(await File.ReadAllTextAsync(target), file);
                        if (inserted is null)
                        {
                            found.Add(new ScaffoldNotice(ScaffoldNoticeKind.Edit, file.InsertInto,
                                $"{file.InsertInto} has no class body the scaffold can add to; add these by hand:{Environment.NewLine}{file.Code}",
                                file.RelativePath) { Code = ScaffoldNoticeCodes.ApplyMethodsByHand });
                            continue;
                        }

                        await File.WriteAllTextAsync(target, inserted);
                        continue;
                    }

                    if (file.AppendClass is not null)
                    {
                        // GH-4891: the handler goes into the file that declares its command. The source
                        // finder reports that file relative to the current directory.
                        var target = Path.Combine(Directory.GetCurrentDirectory(), file.RelativePath);
                        var appended = SliceScaffolder.AppendTo(await File.ReadAllTextAsync(target), file);
                        if (appended is null)
                        {
                            found.Add(new ScaffoldNotice(ScaffoldNoticeKind.Exists, file.AppendClass,
                                $"{file.AppendClass} is already declared there; nothing appended.", file.RelativePath)
                            {
                                Code = ScaffoldNoticeCodes.FileExists
                            });
                            continue;
                        }

                        await File.WriteAllTextAsync(target, appended);
                        continue;
                    }

                    var path = Path.Combine(output, file.RelativePath);
                    if (Path.GetDirectoryName(path) is { Length: > 0 } directory) Directory.CreateDirectory(directory);

                    // CreateNew: a file that appeared since the plan was made is still never overwritten
                    await using var stream = new FileStream(path, FileMode.CreateNew);
                    await using var writer = new StreamWriter(stream);
                    await writer.WriteAsync(file.Code);
                }
            }

            // GH-6682: advice for each declared delivery guarantee or ordering the configuration does not meet
            var report = plan with
            {
                Notices = plan.Notices.Concat(found).Concat(ScaffoldDeliveryNotices.For(model)).ToList()
            };

            if (pendingSpecs is not null)
            {
                // GH-6009: the specifications go through the writer write-specs uses, which writes its own files
                var specs = pendingSpecs.Scaffold(new PendingSpecRequest
                {
                    Model = model,
                    Plan = plan,
                    RootNamespace = rootNamespace,
                    OutputDirectory = output,
                    SpecsDirectory = input.SpecsOutFlag.IsNotEmpty() ? input.SpecsOutFlag!.ToFullPath() : null,
                    SpecsNamespace = input.SpecsNamespaceFlag.IsNotEmpty() ? input.SpecsNamespaceFlag : null,
                    ResolveType = resolveType,
                    WolverineHttp = wolverineHttp,
                    Store = StoreOf(host.Services),
                    ExternalTransports = ExternalTransportsOf(options),
                    // GH-6685: what the delivery failure specifications and the raw-JSON contract tests are written for
                    SendingFailureRoutes = SendingFailureRoutesOf(host.Services.GetRequiredService<IWolverineRuntime>(),
                        model.Slices.SelectMany(x => x.PublishedMessages).Select(resolveType).OfType<Type>()),
                    RawJsonListeners = RawJsonListenersOf(options),
                    StreamIdentity = streamIdentity,
                    DryRun = input.DryRunFlag
                });

                report = new ScaffoldPlan(report.Files.Concat(specs.Files).ToList(), report.Notices.Concat(specs.Notices).ToList());
            }
            if (input.JsonFlag)
            {
                // GH-4928: nothing but the JSON on stdout, so a tool can parse it whole
                await stdout.WriteLineAsync(SliceScaffolder.ToJson(report, model.Name, output, input.DryRunFlag));
                await stdout.FlushAsync();
                return true;
            }

            Console.WriteLine(Headline(model, report, output, input.DryRunFlag));

            foreach (var notice in report.Notices) Console.WriteLine(notice);

            return true;
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    /// <summary>
    ///     The first line of the text report. GH-6124: it says how many files the scaffold has to write for the
    ///     declared-only slices, and when that is none -- a slice can stay declared-only after its code is written,
    ///     a single-stream view until its projection is registered, and the notices below say what is left.
    /// </summary>
    internal static string Headline(EventModelDescriptor model, ScaffoldPlan report, string output, bool dryRun)
    {
        var declaredOnly = model.Slices.Count(SliceScaffolder.IsDeclaredOnly);
        var files = report.Files.Select(x => x.RelativePath).Distinct(StringComparer.Ordinal).Count();
        if (declaredOnly == 0)
        {
            // GH-6703: a raw-JSON contract test is still added for a translation whose handler exists
            return files == 0
                ? $"Every slice of the Event Model '{model.Name}' already has code behind it; nothing to scaffold."
                : $"Every slice of the Event Model '{model.Name}' already has code behind it; the scaffold has {files} file(s) to add to the spec project. " +
                  $"Output: {output}{(dryRun ? " (dry run, nothing written)" : "")}";
        }

        var work = files == 0
            ? "the scaffold has nothing left to write for them, and the notices below say what is left"
            : $"the scaffold has {files} file(s) to write for them";

        return $"The Event Model '{model.Name}' has {declaredOnly} declared slice(s) the model sees no code behind yet; {work}. " +
               $"Output: {output}{(dryRun ? " (dry run, nothing written)" : "")}";
    }

    /// <summary>Find the CLR type behind a descriptor; a name-only declaration matches a type of that name in the application.</summary>
    internal static class TypeResolver
    {
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "CLI scaffold path; never dispatch.")]
        [UnconditionalSuppressMessage("Trimming", "IL2057", Justification = "CLI scaffold path; never dispatch.")]
        public static Func<TypeDescriptor, Type?> For(WolverineOptions options, EventModelDescriptor model)
        {
            // The application assembly, and every assembly a real type in the model comes from
            var assemblies = new List<Assembly>();
            if (options.ApplicationAssembly is { } app) assemblies.Add(app);

            foreach (var name in model.Slices.SelectMany(typesOf).Select(x => x.AssemblyName)
                         .Where(x => x.IsNotEmpty()).Distinct())
            {
                try
                {
                    var assembly = Assembly.Load(name);
                    if (!assemblies.Contains(assembly)) assemblies.Add(assembly);
                }
                catch (Exception)
                {
                    // not loadable here: its types stay unresolved
                }
            }

            Type[] typesIn(Assembly assembly)
            {
                try
                {
                    return assembly.GetTypes();
                }
                catch (ReflectionTypeLoadException e)
                {
                    return e.Types.Where(x => x is not null).ToArray()!;
                }
            }

            var byName = assemblies.SelectMany(typesIn)
                .Where(x => !x.IsNested && !x.IsGenericTypeDefinition)
                .GroupBy(x => x.Name, StringComparer.Ordinal)
                .ToDictionary(x => x.Key, x => x.ToArray(), StringComparer.Ordinal);

            return descriptor =>
            {
                if (descriptor.AssemblyName.IsNotEmpty())
                {
                    try
                    {
                        if (Type.GetType($"{descriptor.FullName}, {descriptor.AssemblyName}", false) is { } type) return type;
                    }
                    catch (Exception)
                    {
                        // fall back to the name
                    }
                }

                return byName.TryGetValue(descriptor.Name, out var candidates) && candidates.Length == 1
                    ? candidates[0]
                    : null;
            };
        }

        private static IEnumerable<TypeDescriptor> typesOf(EventModelSliceDescriptor slice)
        {
            if (slice.CommandType is { } command) yield return command;
            if (slice.StartsStream is { } stream) yield return stream;
            foreach (var type in slice.AggregateTypes.Concat(slice.EmittedEvents).Concat(slice.PublishedMessages)
                         .Concat(slice.ReadModelTypes).Concat(slice.ConsumedEvents).Concat(slice.ReadsFrom))
            {
                yield return type;
            }
        }
    }

    /// <summary>Find the source file that declares a type, below the solution (or project) directory.</summary>
    internal static class SourceFiles
    {
        public static Func<Type, string?> Finder(string startingDirectory)
        {
            var root = SolutionRoot(startingDirectory);
            string[]? files = null;

            return type =>
            {
                files ??= sourceFilesUnder(root).ToArray();

                var declaration = new Regex($@"\b(class|record|struct|interface)\s+(class\s+|struct\s+)?{Regex.Escape(type.Name)}\b");

                bool declares(string file)
                {
                    try
                    {
                        return declaration.IsMatch(File.ReadAllText(file));
                    }
                    catch (IOException)
                    {
                        return false;
                    }
                }

                // The conventional file name first; only then read every file
                var named = files.Where(x => Path.GetFileNameWithoutExtension(x) == type.Name).Where(declares).ToArray();
                var matches = named.Length > 0 ? named : files.Where(declares).ToArray();

                // Prefer the file that also declares the type's namespace
                var chosen = matches.Length <= 1
                    ? matches.FirstOrDefault()
                    : matches.FirstOrDefault(x => type.Namespace is { } ns && File.ReadAllText(x).Contains($"namespace {ns}")) ?? matches[0];

                return chosen is null ? null : Path.GetRelativePath(startingDirectory, chosen);
            };
        }

        private static IEnumerable<string> sourceFilesUnder(string directory)
        {
            var pending = new Stack<string>();
            pending.Push(directory);

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                string[] files, directories;
                try
                {
                    files = Directory.GetFiles(current, "*.cs");
                    directories = Directory.GetDirectories(current);
                }
                catch (Exception)
                {
                    continue;
                }

                foreach (var file in files) yield return file;

                foreach (var child in directories)
                {
                    var name = Path.GetFileName(child);
                    if (name.StartsWith('.') || name is "bin" or "obj" or "node_modules") continue;
                    pending.Push(child);
                }
            }
        }

        internal static string SolutionRoot(string directory)
        {
            for (var current = new DirectoryInfo(directory); current is not null; current = current.Parent)
            {
                // GH-4885: in a git worktree (or a submodule) .git is a *file* pointing at the real
                // repository, so look for either. Missing it walked on up into the parent tree and
                // scanned -- and matched types in -- every checkout beside this one.
                if (current.EnumerateFiles("*.sln").Any() || current.EnumerateFiles("*.slnx").Any() ||
                    current.EnumerateFileSystemInfos(".git").Any())
                {
                    return current.FullName;
                }
            }

            return directory;
        }
    }

    /// <summary>
    ///     GH-6621. Whether the application project in <paramref name="directory" /> -- the one .csproj there, the project
    ///     <c>dotnet run</c> runs -- turns on <c>ImplicitUsings</c>, so a scaffolded file leaves out the usings the SDK brings
    ///     in already. False when there is no single project, or it does not say.
    /// </summary>
    internal static bool ImplicitUsingsIn(string directory)
    {
        try
        {
            var projects = Directory.GetFiles(directory, "*.csproj");
            if (projects.Length != 1) return false;

            var match = Regex.Match(File.ReadAllText(projects[0]), @"<ImplicitUsings>\s*(\w+)\s*</ImplicitUsings>", RegexOptions.IgnoreCase);
            return match.Success && match.Groups[1].Value.ToLowerInvariant() is "enable" or "true";
        }
        catch (IOException)
        {
            return false;
        }
    }

    /// <summary>
    ///     GH-6621 (GH-6610). The external transports the host listens to or publishes on -- every transport but the local
    ///     queues and the stubs -- by name, so the spec project's test host says why it stubs them out.
    /// </summary>
    internal static IReadOnlyList<string> ExternalTransportsOf(WolverineOptions options)
    {
        var names = new List<string>();
        foreach (var transport in options.Transports)
        {
            if (transport.Protocol is "local" or "stub") continue;

            var used = transport.Endpoints().Any(x => x.Role == EndpointRole.Application && (x.IsListener || x.Subscriptions.Count > 0));
            if (used && !names.Contains(transport.Name)) names.Add(transport.Name);
        }

        return names;
    }

    /// <summary>
    ///     GH-6685. Every external endpoint one of <paramref name="messageTypes" /> is explicitly published to
    ///     (<c>PublishMessage&lt;T&gt;().To...()</c>) that has sending failure rules: its own from <c>ConfigureSending(...)</c>,
    ///     or the global <see cref="WolverineOptions.SendingFailure" />. The host is never started: each such endpoint is
    ///     compiled, which applies its delayed configuration -- <c>ConfigureSending(...)</c> is one -- without building a
    ///     sender or connecting to anything.
    /// </summary>
    internal static IReadOnlyList<SendingFailureRoute> SendingFailureRoutesOf(IWolverineRuntime runtime, IEnumerable<Type> messageTypes)
    {
        var types = messageTypes.Distinct().ToList();
        var routes = new List<SendingFailureRoute>();
        if (types.Count == 0) return routes;

        var options = runtime.Options;
        foreach (var transport in options.Transports)
        {
            if (transport.Protocol is "local" or "stub") continue;

            foreach (var endpoint in transport.Endpoints().Where(x => x.Role == EndpointRole.Application).ToArray())
            {
                var published = types.Where(endpoint.ShouldSendMessage).ToList();
                if (published.Count == 0) continue;

                try
                {
                    endpoint.Compile(runtime);
                }
                catch (Exception)
                {
                    // What the endpoint declared before it compiles is all there is to read
                }

                var own = endpoint.SendingFailure is { HasAnyRules: true } policies ? policies : null;
                var global = options.SendingFailure.HasAnyRules ? options.SendingFailure : null;
                if (own is null && global is null) continue;

                var rules = new List<string>();
                if (own is not null) rules.AddRange(WolverineSystemPart.SendingFailureLines(own));
                if (global is not null) rules.AddRange(WolverineSystemPart.SendingFailureLines(global).Select(x => "Globally, " + x));

                var combined = own is null ? global! : global is null ? own : own.CombineWith(global);
                var attempts = SendAttemptsWhenEverySendFails(combined, endpoint.Uri);

                routes.AddRange(published.Select(type =>
                    new SendingFailureRoute(type.FullName ?? type.Name, endpoint.Uri, endpoint.EndpointName, own is not null, rules)
                    {
                        SendAttempts = attempts
                    }));
            }
        }

        return routes;
    }

    /// <summary>
    ///     GH-6685. How many sends of one message the rules make when every send fails, as a stubbed endpoint's
    ///     <c>SimulateSendFailures</c> makes them: the attempt whose continuation is anything but another try. Null when a
    ///     failure matches no rule, or the rules keep retrying.
    /// </summary>
    internal static int? SendAttemptsWhenEverySendFails(SendingFailurePolicies policies, Uri destination)
    {
        var exception = new SimulatedSendFailureException(destination);
        for (var attempt = 1; attempt <= 25; attempt++)
        {
            var envelope = new Envelope { Destination = destination, SendAttempts = attempt };
            switch (policies.DetermineAction(exception, envelope))
            {
                case null:
                    return null;
                case RetryInlineContinuation or ScheduledRetryContinuation or RequeueContinuation:
                    continue;
                default:
                    return attempt;
            }
        }

        return null;
    }

    /// <summary>
    ///     GH-6685. Every listener that reads each message it receives as one type, whatever envelope it lacks:
    ///     <c>ReceiveRawJson&lt;T&gt;()</c> on Kafka and NATS, or <c>DefaultIncomingMessage&lt;T&gt;()</c> on any transport,
    ///     with the external system it is declared to receive from.
    /// </summary>
    internal static IReadOnlyList<RawJsonListener> RawJsonListenersOf(WolverineOptions options)
    {
        var listeners = new List<RawJsonListener>();
        foreach (var transport in options.Transports)
        {
            if (transport.Protocol is "local" or "stub") continue;

            foreach (var endpoint in transport.Endpoints())
            {
                if (!endpoint.IsListener || endpoint.MessageType is not { } type) continue;
                listeners.Add(new RawJsonListener(type.FullName ?? type.Name, endpoint.Uri, endpoint.ExternalSystemName)
                {
                    SupportsRawMessageReading = endpoint.SupportsRawMessageReading
                });
            }
        }

        return listeners;
    }

    // GH-4975: Wolverine.Http registers its Event Model source in AddWolverineHttp(), and the source only
    // describes anything once MapWolverineEndpoints() has built the endpoint graph -- which a host built for
    // a command has done, because Program.cs maps its endpoints before it hands over to the command line
    /// <summary>
    ///     GH-6713. The projections the application's event stores register that name no document they write, less those
    ///     the model already joins to a slice: candidates for a declared view that is joined to none.
    /// </summary>
    public static async Task<IReadOnlyList<TypeDescriptor>> ProjectionsNamingNoDocumentAsync(IServiceProvider services,
        EventModelDescriptor model)
    {
        var registered = await EventModelProjections.RegisteredAsync(services).ConfigureAwait(false);

        return EventModelProjections.NamingNoDocument(registered)
            .Where(x => !model.Slices.Any(s => s.ProjectionTypes.Any(p => EventModelSliceDescriptor.SameType(p, x))))
            .ToList();
    }

    private static async Task<bool> mapsWolverineHttpEndpointsAsync(IServiceProvider services)
    {
        var http = services.GetServices<IEventModelDefinitionSource>()
            .FirstOrDefault(x => x.Subject.Scheme == WolverineEventModelSource.Scheme && x.Subject.Host == "wolverine-http");
        if (http is null) return false;

        try
        {
            return await http.TryCreateAsync(services, CancellationToken.None) is not null;
        }
        catch (Exception)
        {
            // The endpoint graph is there, it just could not be described; it is still mapped
            return true;
        }
    }

    /// <summary>
    ///     Whether the application's event store integrations forward appended events to Wolverine handlers after
    ///     commit: true when any of them does, false when there are some and none does, null when the host registers
    ///     none (no event store integration, so nothing to say).
    /// </summary>
    internal static bool? ForwardsEventsOnCommitOf(IServiceProvider services)
    {
        var integrations = services.GetServices<IWolverineExtension>()
            .OfType<Wolverine.Persistence.EventSourcing.Forwarding.IEventForwarding>()
            .ToList();

        return integrations.Count == 0 ? null : integrations.Any(x => x.ForwardsEventsOnCommit);
    }

    // GH-6009: the store decides how the spec project's test host runs the async daemon, as write-specs --store does.
    // GH-6605: "wolverine" when Wolverine runs the store's projections as agents, so the fixture names no store-side
    // daemon (MartenDaemonModeIsSolo() would shadow Wolverine's coordinator, and the host is refused at start)
    internal static string? StoreOf(IServiceProvider services)
    {
        var store = EventStoreOf(services);

        // Registered only under UseWolverineManagedEventSubscriptionDistribution, and asked without building anything
        return store is not null && services.GetService<IServiceProviderIsService>()?.IsService(typeof(Wolverine.Runtime.Agents.IEventSubscriptionAgentFamily)) == true
            ? "wolverine"
            : store;
    }

    /// <summary>GH-6649. The host's event store -- <c>marten</c>, <c>polecat</c> or <c>fisher</c> -- or null when it has none of them.</summary>
    internal static string? EventStoreOf(IServiceProvider services)
        => services.GetServices<JasperFx.Events.IEventStore>().FirstOrDefault()?.GetType().Assembly.GetName().Name switch
        {
            "Marten" => "marten",
            "Polecat" => "polecat",
            "Fisher" => "fisher",
            _ => null
        };

    /// <summary>
    ///     GH-6649. Does the application reference the store's ASP.NET Core package, which holds the
    ///     <c>StreamAggregate&lt;T&gt;</c> a scaffolded query streams its view with? WolverineFx.Http.Marten brings
    ///     Marten.AspNetCore; Polecat.AspNetCore and Fisher.AspNetCore are referenced by the application itself.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2057", Justification = "CLI scaffold path; never dispatch.")]
    internal static bool StoreAspNetCoreReferenced(string store)
    {
        var package = store switch
        {
            "marten" => "Marten.AspNetCore",
            "polecat" => "Polecat.AspNetCore",
            "fisher" => "Fisher.AspNetCore",
            _ => null
        };
        if (package is null) return false;

        try
        {
            return Type.GetType($"{package}.StreamAggregate`1, {package}", false) is not null;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // GH-6531: how the host's event store keys its streams, so a stream nothing else names an identity for is keyed the
    // way the store will key it. Null when the host has no event store, or one that cannot say
    internal static JasperFx.Events.StreamIdentity? StreamIdentityOf(IServiceProvider services)
    {
        if (services.GetServices<JasperFx.Events.IEventStore>().FirstOrDefault() is not { } store) return null;

        try
        {
            return store.StreamIdentity;
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    // GH-6379: the tag types the host's event stores register already, so the register-dcb-tags notice leaves them
    // out. Null when the host has no event store that exposes its registry, and the notice then lists every tag type
    internal static IReadOnlyCollection<Type>? RegisteredTagTypesOf(IServiceProvider services)
        => EventTagRegistries.RegistriesIn(services) is { Count: > 0 } registries
            ? registries.SelectMany(x => x.TagTypes).Select(x => x.TagType).Distinct().ToList()
            : null;

    // wolverine#4865: the store's own multi-stream projection base, found from the event store the host
    // registers -- the scaffold never references a store package
    private static string? multiStreamProjectionBaseOf(IServiceProvider services)
    {
        var store = services.GetServices<JasperFx.Events.IEventStore>().FirstOrDefault();
        return store?.GetType().Assembly.GetName().Name switch
        {
            "Marten" => "Marten.Events.Projections.MultiStreamProjection",
            "Polecat" => "Polecat.Projections.MultiStreamProjection",
            "Fisher" => "Fisher.Projections.MultiStreamProjection",
            _ => null
        };
    }
}
