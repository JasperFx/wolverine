using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using JasperFx.CodeGeneration;
using JasperFx.CommandLine;
using JasperFx.Core;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Wolverine.Configuration.EventModeling;

/// <summary>
///     Assembles the full Event Model of a host — Wolverine's derived chain roles, Wolverine.HTTP's, and
///     any jasperfx#687 overlay the application registered — and writes it as JSON (GH-3990). The JSON is
///     the wire descriptor exactly as CritterWatch serialises it (camelCase, enums as strings), so the
///     file round-trips through <see cref="EventModelDescriptor" /> and renders in the shared Event
///     Modeling component with the same output CritterWatch shows for the same host.
/// </summary>
public static class WolverineEventModelExport
{
    /// <summary>
    ///     The serializer settings the export writes with — the same shape CritterWatch puts on the wire.
    /// </summary>
    public static JsonSerializerOptions SerializerOptions { get; } = buildSerializerOptions();

    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "CLI / diagnostic path, not dispatch; the non-generic JsonStringEnumConverter is what CritterWatch's wire format uses, and the descriptor tree is reflection-serialised like ServiceCapabilities.")]
    private static JsonSerializerOptions buildSerializerOptions() => new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    ///     <see cref="AssembleSetAsync" />, folded into a single descriptor for a caller whose wire cannot
    ///     carry more than one model.
    /// </summary>
    /// <remarks>
    ///     <b>Lossy when the host hosts several models — and now says so.</b> The fold is
    ///     <see cref="EventModelSetDescriptor.Collapse" />, which appends a <c>ModelCollapse</c> hotspot
    ///     naming every model that went in. GH-4424: this path used to do the same fold implicitly and
    ///     report nothing at all, so a host assembling two models lost one of the names outright and had
    ///     its slices merged into the other, under a label naming the service.
    /// </remarks>
    public static async Task<EventModelDescriptor> AssembleAsync(IServiceProvider services, string? modelName = null,
        CancellationToken token = default)
    {
        var set = await AssembleSetAsync(services, token: token).ConfigureAwait(false);

        // GH-4424: a name SELECTS a model when the host has one by that name — the flag chooses rather
        // than renames. Failing that it names the collapsed model, which is what it always did.
        if (modelName is not null && set.Find(modelName) is { } selected) return selected;

        return set.Collapse(modelName);
    }

    /// <summary>
    ///     Walk every registered <see cref="IEventModelDefinitionSource" /> and return the models this
    ///     service hosts — one per model name — inside the service-scoped
    ///     <see cref="EventModelSetDescriptor" /> envelope. GH-4424.
    /// </summary>
    /// <remarks>
    ///     <para>
    ///     Several models in one host is legal and increasingly ordinary: each of the three Critter Stack
    ///     stores can name its own model through <c>StoreOptions.EventModelName</c>, and a modular monolith
    ///     registers an ancillary store per module. <see cref="AssembleAsync" /> folds them for a caller
    ///     that cannot carry more than one; this is the shape that keeps them.
    ///     </para>
    ///     <para>
    ///     GH-4385: the descriptors go through <see cref="EventModelSliceAlignment" /> first, so a declared
    ///     model and the code it describes merge on the handler type they agree about rather than sliding
    ///     past each other on names they were never going to compute the same way.
    ///     </para>
    ///     <para>
    ///     This deliberately does <b>not</b> call <c>EventModelDiscovery.AssembleSetAsync</c>, which has
    ///     exactly this signature and would otherwise be the obvious delegation: it walks
    ///     <c>DiscoverAsync</c> itself, so it never sees the alignment above and would silently drop it.
    ///     Grouping by name is <see cref="EventModelSetDescriptor.For" />, which is the part of it that is
    ///     wanted here.
    ///     </para>
    /// </remarks>
    public static async Task<EventModelSetDescriptor> AssembleSetAsync(IServiceProvider services,
        string? serviceName = null, CancellationToken token = default)
    {
        // GH-6630: before any source reads the endpoints, so Wolverine.HTTP's outbound edges see the conventional
        // senders an unstarted host would otherwise lack as well
        WolverineEventModelSource.DiscoverConventionalEndpointsOnUnstartedHost(services);

        var discovered = await EventModelDiscovery.DiscoverAsync(services, token).ConfigureAwait(false);
        // GH-6553: a pattern the declared model gives a slice wins over the one the code derives
        var aligned = EventModelSliceAlignment.AlignDeclaredPatterns(
            EventModelSliceAlignment.AlignActorNames(EventModelSliceAlignment.AlignSliceNames(discovered)));
        var name = serviceName ?? services.GetService<WolverineOptions>()?.ServiceName ?? "Wolverine";

        var set = EventModelSetDescriptor.For(name, aligned);

        // jasperfx#1371: the events in the streams and the projection documents get their fields, whichever source
        // named them
        var derivation = EventModelDerivation.For(services);
        var models = set.Models.Select(x => EventModelShapes.WithStreamAndProjectionShapes(x, derivation)).ToList();

        // GH-6372: a View whose projection writes its documents in its own code (a batch IProjection, an
        // EventProjection) gets the projection the store registered for its read model. The stores are asked only
        // when some view still has none.
        if (models.Any(EventModelProjections.HasViewsWithoutProjections))
        {
            var registered = await EventModelProjections.RegisteredAsync(services, token).ConfigureAwait(false);
            models = models.Select(x => EventModelProjections.WithRegisteredProjections(x, registered)).ToList();
        }

        // GH-6682: a slice that appends events and publishes a message nobody gave a delivery guarantee asks whether the
        // message must commit with the events. After the merge, because the declaration may come from any source
        models = models.Select(EventModelDelivery.WithUndeclaredDeliveryQuestions).ToList();

        return set with { Models = models };
    }

    /// <summary>
    ///     GH-5004 (jasperfx#997): read the specification manifest out of each spec assembly handed to
    ///     <c>--specs</c>. A path that does not exist throws <see cref="FileNotFoundException" /> naming it; an
    ///     assembly that carries no manifest is only reported through <paramref name="warn" />, since a spec
    ///     project built before its generator wrote one is ordinary rather than a mistake.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "CLI / diagnostic path, not dispatch; loading the spec assembly and reading its generated manifest is reflection by design.")]
    public static IReadOnlyList<SpecificationBindingDescriptor> LoadSpecifications(IEnumerable<string> specAssemblyPaths,
        Action<string>? warn = null)
    {
        var bindings = new List<SpecificationBindingDescriptor>();
        foreach (var path in specAssemblyPaths)
        {
            var loaded = SpecificationManifest.Load(path);
            if (loaded.Count == 0)
            {
                warn?.Invoke($"The assembly at '{Path.GetFullPath(path)}' carries no specification manifest, so it links no specifications.");
            }

            bindings.AddRange(loaded);
        }

        return bindings;
    }

    /// <summary>
    ///     GH-5004: join <paramref name="specifications" /> onto every model in the set with
    ///     <see cref="EventModelSpecifications.Link" />, or onto only the one named <paramref name="modelName" />
    ///     when the caller selected one. Run before the set is collapsed or a model chosen, so what is rendered
    ///     or exported is what was linked.
    /// </summary>
    public static EventModelSetDescriptor LinkSpecifications(EventModelSetDescriptor set,
        IReadOnlyList<SpecificationBindingDescriptor> specifications, string? modelName = null)
    {
        if (specifications.Count == 0) return set;

        return set with
        {
            Models = set.Models
                .Select(x => modelName.IsEmpty() || x.Name == modelName
                    ? EventModelSpecifications.Link(x, BindTriggerSpecifications(x, specifications))
                    : x)
                .ToList()
        };
    }

    /// <summary>
    ///     GH-6608. A specification that acts by receiving an automation's trigger event
    ///     (<c>WhenReceived(new PriceChanged(…))</c>) binds by that event's type, and once the automation has claimed
    ///     its trigger handler (<see cref="EventModelSliceAlignment.AlignSliceNames" />) no slice handles that type as
    ///     its command any more, so the specification linked nowhere. Such a binding is pointed at the one Automation
    ///     slice that hears the event, in the binding's domain when it names one. A binding naming its slice, or one
    ///     some slice still handles as its command, is left as it is.
    /// </summary>
    internal static IReadOnlyList<SpecificationBindingDescriptor> BindTriggerSpecifications(EventModelDescriptor model,
        IReadOnlyList<SpecificationBindingDescriptor> specifications)
    {
        List<SpecificationBindingDescriptor>? rebound = null;

        for (var i = 0; i < specifications.Count; i++)
        {
            var binding = specifications[i];
            if (binding.SliceName is not null || binding.CommandType is not { } trigger) continue;
            if (model.Slices.Any(x => x.CommandType is { } command && EventModelSliceDescriptor.SameType(command, trigger))) continue;

            var hearing = model.Slices
                .Where(x => x.Pattern == SlicePattern.Automation)
                .Where(x => x.ConsumedEvents.Any(e => EventModelSliceDescriptor.SameType(e, trigger)))
                .Where(x => binding.Domain is null || string.Equals(x.Domain, binding.Domain, StringComparison.Ordinal))
                .ToList();
            if (hearing.Count != 1) continue;

            rebound ??= specifications.ToList();
            rebound[i] = binding with { SliceName = hearing[0].Name };
        }

        return rebound ?? specifications;
    }

    /// <summary>
    ///     The <c>--specs</c> step both model commands share: load and link, or say why not and fail.
    /// </summary>
    internal static bool TryLinkSpecifications(ref EventModelSetDescriptor set, IReadOnlyList<string>? specAssemblyPaths,
        string? modelName)
        => TryLinkSpecifications(ref set, specAssemblyPaths, modelName, out _);

    /// <summary>
    ///     As above. GH-6488: <paramref name="specificationsRead" /> is true only when at least one specification
    ///     came out of the <c>--specs</c> assemblies, so an assembly with no manifest still counts as nothing read.
    /// </summary>
    internal static bool TryLinkSpecifications(ref EventModelSetDescriptor set, IReadOnlyList<string>? specAssemblyPaths,
        string? modelName, out bool specificationsRead)
    {
        specificationsRead = false;
        if (specAssemblyPaths is not { Count: > 0 }) return true;

        try
        {
            var specifications = LoadSpecifications(specAssemblyPaths, Console.WriteLine);
            specificationsRead = specifications.Count > 0;
            set = LinkSpecifications(set, specifications, modelName);
            return true;
        }
        catch (FileNotFoundException e)
        {
            Console.WriteLine(e.Message);
            return false;
        }
    }

    /// <summary>Serialize a model with <see cref="SerializerOptions" />.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "CLI / diagnostic path, not dispatch; the descriptor tree is bounded and reflection-serialised like ServiceCapabilities.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "CLI / diagnostic path, not dispatch; the descriptor tree is bounded and reflection-serialised like ServiceCapabilities.")]
    public static Task WriteAsync(EventModelDescriptor model, Stream stream, CancellationToken token = default)
        => JsonSerializer.SerializeAsync(stream, model, SerializerOptions, token);

    /// <summary>Serialize a model with <see cref="SerializerOptions" />.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "CLI / diagnostic path, not dispatch; the descriptor tree is bounded and reflection-serialised like ServiceCapabilities.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "CLI / diagnostic path, not dispatch; the descriptor tree is bounded and reflection-serialised like ServiceCapabilities.")]
    public static string ToJson(EventModelDescriptor model) => JsonSerializer.Serialize(model, SerializerOptions);

    /// <summary>Read a model back from the JSON the export wrote.</summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "CLI / diagnostic path, not dispatch; the descriptor tree is bounded and reflection-serialised like ServiceCapabilities.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "CLI / diagnostic path, not dispatch; the descriptor tree is bounded and reflection-serialised like ServiceCapabilities.")]
    public static EventModelDescriptor? FromJson(string json) => JsonSerializer.Deserialize<EventModelDescriptor>(json, SerializerOptions);
}

public class EventModelInput : NetCoreInput
{
    /// <summary>
    ///     GH-4146: defaults to null rather than to <c>event-model.json</c> so that <c>--url</c> on its own
    ///     publishes without also dropping a file next to the application. With neither flag the command
    ///     still writes <see cref="DefaultJsonFile" />, exactly as it always has.
    /// </summary>
    [Description("Path of the JSON file to write the Event Model to; defaults to event-model.json unless --url is given")]
    [FlagAlias("json", 'j')]
    public string? JsonFlag { get; set; }

    [Description("Which of the application's Event Models to export, when it hosts more than one. Without it, several models are folded into one with a ModelCollapse hotspot")]
    public string? NameFlag { get; set; }

    /// <summary>
    ///     GH-4146: PUT the assembled descriptor to a monitor instead of (or as well as) writing it to a
    ///     file, so the design-time loop is one command: <c>dotnet watch run -- event-model --url ...</c>.
    /// </summary>
    [Description("URL of a monitor to PUT the assembled Event Model to: the console's address or its /event-model canvas page, either of which becomes the console's /api/event-model, or the full URL of an endpoint; composes with --json")]
    [FlagAlias("url", 'u')]
    public string? UrlFlag { get; set; }

    /// <summary>
    ///     GH-5004: link slices to their specifications from each spec assembly's manifest. Several spec
    ///     projects go after one flag: <c>--specs a.dll b.dll</c>.
    /// </summary>
    [Description("Paths to specification assemblies whose manifests link slices to their specifications")]
    [FlagAlias("specs", true)]
    public List<string> SpecsFlag { get; set; } = new();

    /// <summary>
    ///     GH-6007: <c>json</c> (the default) writes the descriptor; <c>mermaid</c> writes a Mermaid
    ///     <c>eventmodeling</c> diagram of it instead (<see cref="EventModelMermaid" />); <c>emspec</c> writes
    ///     EM Spec JSON, the eventmodelers.ai <c>config.json</c> shape (<see cref="EventModelEmSpec" />).
    /// </summary>
    [Description("Output format: json (the default), mermaid (a Mermaid eventmodeling diagram) or emspec (EM Spec JSON, eventmodelers.ai's config.json)")]
    [FlagAlias("format", true)]
    public string FormatFlag { get; set; } = JsonFormat;

    /// <summary>
    ///     GH-6007: where the output goes, whatever its format. <c>--json</c> keeps meaning the same for the JSON
    ///     form; this is the flag that is not misnamed when the file is a diagram.
    /// </summary>
    [Description("Path of the file to write; defaults to event-model.json, event-model.mmd or event-model.emspec.json by --format, unless --url is given")]
    [FlagAlias("output", 'o')]
    public string? OutputFlag { get; set; }

    /// <summary>Where the Event Model goes when neither <c>--json</c> nor <c>--url</c> is supplied.</summary>
    public const string DefaultJsonFile = "event-model.json";

    /// <summary>Where the diagram goes under <c>--format mermaid</c> when <c>--output</c> is not supplied.</summary>
    public const string DefaultMermaidFile = "event-model.mmd";

    /// <summary>Where the EM Spec JSON goes under <c>--format emspec</c> when <c>--output</c> is not supplied.</summary>
    public const string DefaultEmSpecFile = "event-model.emspec.json";

    public const string JsonFormat = "json";
    public const string MermaidFormat = "mermaid";
    public const string EmSpecFormat = "emspec";

    /// <summary><c>--format mermaid</c>, in any casing.</summary>
    internal bool IsMermaid => string.Equals(FormatFlag, MermaidFormat, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>--format emspec</c>, in any casing.</summary>
    internal bool IsEmSpec => string.Equals(FormatFlag, EmSpecFormat, StringComparison.OrdinalIgnoreCase);

    /// <summary><c>--format json</c> or no <c>--format</c> at all, in any casing.</summary>
    internal bool IsJson => FormatFlag.IsEmpty() || string.Equals(FormatFlag, JsonFormat, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    ///     The file to write, or null when <c>--url</c> was given without <c>--json</c> and the descriptor
    ///     should only be published.
    /// </summary>
    internal string? ResolveJsonPath()
    {
        if (OutputFlag.IsNotEmpty())
        {
            return OutputFlag;
        }

        if (JsonFlag.IsNotEmpty())
        {
            return JsonFlag;
        }

        return UrlFlag.IsEmpty() ? DefaultJsonFile : null;
    }

    /// <summary>The file the diagram goes to under <c>--format mermaid</c>: <c>--output</c> or the default.</summary>
    internal string ResolveMermaidPath() => OutputFlag.IsNotEmpty() ? OutputFlag! : DefaultMermaidFile;

    /// <summary>The file the EM Spec JSON goes to under <c>--format emspec</c>: <c>--output</c> or the default.</summary>
    internal string ResolveEmSpecPath() => OutputFlag.IsNotEmpty() ? OutputFlag! : DefaultEmSpecFile;

    /// <summary>
    ///     Why the flags do not go together, or null when they do. A monitor takes the JSON descriptor and
    ///     nothing else, and <c>--json</c> names the JSON file, so neither has a meaning beside another format.
    /// </summary>
    internal string? Validate()
    {
        if (!IsJson && !IsMermaid && !IsEmSpec)
        {
            return $"'{FormatFlag}' is not a format this command writes. Use --format {JsonFormat}, --format {MermaidFormat} or --format {EmSpecFormat}.";
        }

        if (!IsJson && UrlFlag.IsNotEmpty())
        {
            return $"A monitor takes the JSON descriptor, so --url does not go with --format {FormatFlag.ToLowerInvariant()}. Drop --url, or publish the JSON form.";
        }

        if (IsMermaid && JsonFlag.IsNotEmpty())
        {
            return "--json names the JSON file. With --format mermaid, name the diagram's file with --output.";
        }

        if (IsEmSpec && JsonFlag.IsNotEmpty())
        {
            return "--json names the descriptor's JSON file. With --format emspec, name the EM Spec file with --output.";
        }

        return null;
    }
}

/// <summary>
///     <c>dotnet run -- event-model [--json &lt;path&gt;] [--url &lt;monitor&gt;]</c>: write the host's merged
///     Event Model as JSON, publish it to a monitor, or both — without a running fleet (GH-3990). The host is
///     built but <b>never started</b>: the handler graph is compiled by resolving the code file collections —
///     the <c>wolverine-diagnostics describe-handlers</c> trick — so no transport is opened, no database is
///     touched, and no runtime compiler is needed.
///
///     <para>GH-4146: with <c>--url</c> the whole design-time loop becomes
///     <c>dotnet watch run -- event-model --url http://localhost:5525</c>. Note that the rebuild has to come
///     from <c>dotnet watch</c> and not from a <c>--watch</c> flag here: this process already has the
///     assembly loaded, so an internal loop would re-serialise the same chains forever and never see an
///     edit. Only a fresh process picks up recompiled handlers.</para>
/// </summary>
[Description("Write the application's Event Model — the roles every handler, HTTP and gRPC chain derives about itself, plus any registered overlay — as JSON, without a running fleet",
    Name = "event-model")]
public class EventModelCommand : JasperFxAsyncCommand<EventModelInput>
{
    public EventModelCommand()
    {
        Usage("Write the Event Model to event-model.json");
        Usage("Write the Event Model to the designated file").Arguments();
        Usage("Write the Event Model as a Mermaid eventmodeling diagram to event-model.mmd").Arguments().ValidFlags(x => x.FormatFlag, x => x.OutputFlag!);
        Usage("Write the Event Model as EM Spec JSON (eventmodelers.ai's config.json) to event-model.emspec.json").Arguments().ValidFlags(x => x.FormatFlag, x => x.OutputFlag!);
    }

    /// <summary>
    ///     GH-4146: how long to wait on the monitor before giving up. The point of <c>--url</c> is a fast
    ///     design-time loop, so a monitor that is not answering has to fail quickly rather than stall
    ///     <c>dotnet watch</c>.
    /// </summary>
    internal static TimeSpan PublishTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    ///     GH-6507: the path of a console's Event Model endpoint, on critterstack and <c>bobcat ui</c> alike.
    /// </summary>
    internal const string EventModelEndpointPath = "/api/event-model";

    /// <summary>
    ///     GH-6523: the path of the console's Event Model canvas page, which is the URL people copy from the browser.
    /// </summary>
    internal const string CanvasPagePath = "/event-model";

    /// <summary>
    ///     GH-6507: where <c>--url</c> PUTs. The console's own address names no path: it is what the browser shows,
    ///     and what <c>bobcat watch-event-model</c> and <c>bobcat import-event-model</c> take, and a PUT to it
    ///     answers 404. So a URL with no path gets the console's <see cref="EventModelEndpointPath" />, as Bobcat's
    ///     commands add it. GH-6523: so does the canvas page's own URL, <see cref="CanvasPagePath" /> with or without a
    ///     trailing slash, which is what the browser shows while the canvas is open. Any other URL with a path is used
    ///     as given: the endpoint itself (what <c>bobcat watch-event-model</c> passes), a named source under it, or any
    ///     other endpoint that takes the descriptor.
    /// </summary>
    internal static Uri EndpointOf(Uri url)
        => url.AbsolutePath.TrimEnd('/') is "" || url.AbsolutePath.TrimEnd('/').Equals(CanvasPagePath, StringComparison.OrdinalIgnoreCase)
            ? new UriBuilder(url) { Path = EventModelEndpointPath }.Uri
            : url;

    /// <summary>
    ///     GH-6507 / GH-6523: what a 404 from <paramref name="monitor" /> says <c>--url</c> has to name, or null when the
    ///     URL already names the endpoint the hint would suggest. The suggestion keeps the path the caller gave, less the
    ///     canvas page or the endpoint's own path, so a console served under a base path such as
    ///     <c>https://host/bobcat</c> is suggested as <c>https://host/bobcat/api/event-model</c> and not as the host alone.
    /// </summary>
    internal static string? NotFoundHintFor(Uri monitor)
    {
        var path = monitor.AbsolutePath.TrimEnd('/');

        // The console's base path: what comes before its endpoint (or a named source under it), else before the
        // canvas page, else the whole path the caller gave
        var basePath = path;
        var endpoint = path.IndexOf(EventModelEndpointPath, StringComparison.OrdinalIgnoreCase);
        if (endpoint >= 0 && (path.Length == endpoint + EventModelEndpointPath.Length || path[endpoint + EventModelEndpointPath.Length] == '/'))
        {
            basePath = path[..endpoint];
        }
        else if (path.EndsWith(CanvasPagePath, StringComparison.OrdinalIgnoreCase))
        {
            basePath = path[..^CanvasPagePath.Length];
        }

        var endpointPath = basePath + EventModelEndpointPath;
        if (path.Equals(endpointPath, StringComparison.OrdinalIgnoreCase)) return null;

        var authority = monitor.GetLeftPart(UriPartial.Authority);

        // Only an address with no path gets the endpoint's path added, so a console under a base path is named in full
        return basePath.Length == 0
            ? $"--url takes the console's address, such as {authority}, or the full URL of its Event Model endpoint, such as {authority}{endpointPath}."
            : $"--url takes the full URL of the Event Model endpoint of a console served under a base path, such as {authority}{endpointPath}.";
    }

    public override async Task<bool> Execute(EventModelInput input)
    {
        if (input.Validate() is { } problem)
        {
            Console.WriteLine(problem);
            return false;
        }

        Uri? monitor = null;
        if (input.UrlFlag.IsNotEmpty())
        {
            if (!Uri.TryCreate(input.UrlFlag, UriKind.Absolute, out monitor) ||
                (monitor.Scheme != Uri.UriSchemeHttp && monitor.Scheme != Uri.UriSchemeHttps))
            {
                Console.WriteLine($"'{input.UrlFlag}' is not a valid absolute http:// or https:// URL.");
                return false;
            }

            monitor = EndpointOf(monitor);
        }

        var jsonPath = input.ResolveJsonPath();

        // Set BEFORE the host is built, exactly as the codegen and wolverine-diagnostics commands do,
        // so Wolverine bootstraps in lightweight mode — no handler registry consumption, no
        // transport or durability side effects.
        DynamicCodeBuilder.WithinCodegenCommand = true;

        try
        {
            using var host = input.BuildHost();

            // The host is NOT started. Resolving the code file collections compiles the handler graph
            // (the same trick wolverine-diagnostics describe-handlers uses): no transports are opened,
            // no database is touched, and no Roslyn is needed — a TypeLoadMode.Dynamic app without
            // WolverineFx.RuntimeCompilation still exports. Wolverine.HTTP's chains were discovered
            // when the application mapped its endpoints, before this command ran, so they are there too.
            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var set = await WolverineEventModelExport.AssembleSetAsync(host.Services);
            if (!WolverineEventModelExport.TryLinkSpecifications(ref set, input.SpecsFlag, input.NameFlag))
            {
                return false;
            }

            // GH-4424. --name SELECTS which model to export rather than renaming a fold of all of them,
            // and an unnamed export of a host with several no longer picks a survivor in silence.
            EventModelDescriptor model;
            if (input.NameFlag.IsNotEmpty())
            {
                if (set.Find(input.NameFlag!) is not { } selected)
                {
                    var hosted = set.Models.Count == 0
                        ? "no Event Models at all"
                        : string.Join(", ", set.Models.Select(x => $"'{x.Name}'"));
                    Console.WriteLine(
                        $"This application hosts no Event Model named '{input.NameFlag}'. It hosts {hosted}.");
                    return false;
                }

                model = selected;
            }
            else if (set.Sole is { } sole)
            {
                model = sole;
            }
            else
            {
                model = set.Collapse();

                if (set.IsAmbiguous)
                {
                    Console.WriteLine(
                        $"This application hosts {set.Models.Count} Event Models ({string.Join(", ", set.Models.Select(x => $"'{x.Name}'"))}), so they were folded into one named '{model.Name}' with a ModelCollapse hotspot recording the loss. Pass --name to export one of them on its own.");
                }
            }

            var summary =
                $"the Event Model '{model.Name}' ({model.Slices.Count} slices, {model.Aggregates.Count} aggregates)";

            // GH-6007: the diagram instead of the descriptor. A file only; there is no monitor for it.
            if (input.IsMermaid)
            {
                var mermaidPath = input.ResolveMermaidPath().ToFullPath();
                if (Path.GetDirectoryName(mermaidPath) is { Length: > 0 } mermaidDirectory)
                {
                    Directory.CreateDirectory(mermaidDirectory);
                }

                await File.WriteAllTextAsync(mermaidPath, EventModelMermaid.Render(model));
                Console.WriteLine($"Wrote {summary} as a Mermaid eventmodeling diagram to {mermaidPath}");
                return true;
            }

            // GH-6007: the EM Spec JSON (eventmodelers.ai's config.json) instead of the descriptor. A file only.
            if (input.IsEmSpec)
            {
                var emSpecPath = input.ResolveEmSpecPath().ToFullPath();
                if (Path.GetDirectoryName(emSpecPath) is { Length: > 0 } emSpecDirectory)
                {
                    Directory.CreateDirectory(emSpecDirectory);
                }

                await File.WriteAllTextAsync(emSpecPath, EventModelEmSpec.Render(model));
                Console.WriteLine($"Wrote {summary} as EM Spec JSON to {emSpecPath}");
                return true;
            }

            if (jsonPath is not null)
            {
                var path = jsonPath.ToFullPath();
                if (Path.GetDirectoryName(path) is { Length: > 0 } directory)
                {
                    Directory.CreateDirectory(directory);
                }

                await using (var stream = new FileStream(path, FileMode.Create))
                {
                    await WolverineEventModelExport.WriteAsync(model, stream);
                    await stream.FlushAsync();
                }

                Console.WriteLine($"Wrote {summary} to {path}");
            }

            if (monitor is not null)
            {
                // GH-5067: say which checkout this half came from, so the monitor can tell it from a stale
                // half pushed by an older build, another checkout or another repository
                var contentRoot = host.Services.GetService<IHostEnvironment>()?.ContentRootPath;
                var origin = EventModelPushOrigin.Detect(contentRoot.IsNotEmpty()
                    ? contentRoot!
                    : Directory.GetCurrentDirectory());

                return await publishAsync(model, origin.AppendTo(monitor), summary);
            }

            return true;
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    /// <summary>
    ///     GH-4146. PUT the descriptor to the monitor as the same JSON the file form writes. Wolverine takes
    ///     no reference on the monitor — this is an HTTP PUT to whatever URL the caller names, the
    ///     wire-not-reference posture CritterWatch already takes — so any endpoint that accepts the
    ///     descriptor works, and nothing here knows what is on the other end.
    ///
    ///     <para>Every failure is reported as a sentence and a non-zero exit rather than a stack trace: this
    ///     runs inside <c>dotnet watch</c>, where a monitor that is simply not running yet is the ordinary
    ///     case and must not look like a crash.</para>
    /// </summary>
    private static async Task<bool> publishAsync(EventModelDescriptor model, Uri monitor, string summary)
    {
        using var client = new HttpClient { Timeout = PublishTimeout };

        try
        {
            var json = WolverineEventModelExport.ToJson(model);
            using var content = new StringContent(json, System.Text.Encoding.UTF8, "application/json");
            using var response = await client.PutAsync(monitor, content);

            if (!response.IsSuccessStatusCode)
            {
                var body = await response.Content.ReadAsStringAsync();
                Console.WriteLine(
                    $"The monitor at {monitor} rejected {summary}: HTTP {(int)response.StatusCode} {response.ReasonPhrase}.");
                if (body.IsNotEmpty())
                {
                    Console.WriteLine(body.Trim());
                }

                // GH-6507: a 404 from a path of the caller's own is most likely the wrong path
                if (response.StatusCode == System.Net.HttpStatusCode.NotFound && NotFoundHintFor(monitor) is { } hint)
                {
                    Console.WriteLine(hint);
                }

                return false;
            }

            Console.WriteLine($"Published {summary} to {monitor}");
            return true;
        }
        catch (TaskCanceledException)
        {
            Console.WriteLine($"The monitor at {monitor} did not respond within {PublishTimeout.TotalSeconds:0.#} seconds.");
            return false;
        }
        catch (HttpRequestException e)
        {
            Console.WriteLine($"Could not reach the monitor at {monitor}: {e.Message}");
            return false;
        }
    }
}
