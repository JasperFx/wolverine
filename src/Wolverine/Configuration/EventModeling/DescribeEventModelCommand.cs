using JasperFx.CodeGeneration;
using JasperFx.CommandLine;
using JasperFx.Core;
using JasperFx.Events.EventModeling;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Console;
using Microsoft.Extensions.Options;
using Spectre.Console;

namespace Wolverine.Configuration.EventModeling;

public class DescribeEventModelInput : NetCoreInput
{
    [Description("Which of the application's Event Models to describe, when it hosts more than one")]
    [FlagAlias("model", true)]
    public string? ModelFlag { get; set; }

    [Description("Only the slices in this chapter")]
    [FlagAlias("chapter", true)]
    public string? ChapterFlag { get; set; }

    [Description("Only the slices in this domain")]
    [FlagAlias("domain", true)]
    public string? DomainFlag { get; set; }

    [Description("Only the slices with an open question (a hotspot) on them")]
    [FlagAlias("hotspots-only", true)]
    public bool HotspotsOnlyFlag { get; set; }

    /// <summary>GH-5004: as <c>event-model --specs</c>; several spec projects go after one flag.</summary>
    [Description("Paths to specification assemblies whose manifests link slices to their specifications")]
    [FlagAlias("specs", true)]
    public List<string> SpecsFlag { get; set; } = new();

    /// <summary>
    ///     GH-6007: the model as a Mermaid <c>eventmodeling</c> diagram on standard output instead of the report,
    ///     for a terminal to pipe into a file or a clipboard. <c>--chapter</c>, <c>--domain</c> and
    ///     <c>--hotspots-only</c> narrow the diagram the way they narrow the report.
    /// </summary>
    [Description("Write the model as a Mermaid eventmodeling diagram instead of the report")]
    [FlagAlias("mermaid", true)]
    public bool MermaidFlag { get; set; }

    /// <summary>
    ///     GH-6007: the model as EM Spec JSON (eventmodelers.ai's <c>config.json</c>) on standard output instead of
    ///     the report, narrowed by the same flags as <see cref="MermaidFlag" />.
    /// </summary>
    [Description("Write the model as EM Spec JSON (eventmodelers.ai's config.json) instead of the report")]
    [FlagAlias("emspec", true)]
    public bool EmSpecFlag { get; set; }

    /// <summary>
    ///     GH-6084: write the <c>--mermaid</c> diagram, the <c>--emspec</c> JSON or the plain-text report to this file,
    ///     and nothing else, instead of standard output.
    /// </summary>
    [Description("Write the --mermaid diagram, the --emspec JSON or the plain-text report to this file instead of standard output")]
    [FlagAlias("out", true)]
    public string? OutFlag { get; set; }

    /// <summary>Whether the command replaces the report with an export, <c>--mermaid</c> or <c>--emspec</c>.</summary>
    internal bool Exporting => MermaidFlag || EmSpecFlag;
}

/// <summary>
///     <c>dotnet run -- describe-event-model</c> (GH-4917): the assembled Event Model for a person to read,
///     rather than the JSON <c>event-model</c> writes for tools. Built the same way, without starting the host.
///     Plain text when the output is redirected, so it pastes into an issue or a pull request.
/// </summary>
[Description("Describe the application's Event Model -- every slice by domain and chapter, with its trigger, aggregate, events, code, specifications and hotspots",
    Name = "describe-event-model")]
public class DescribeEventModelCommand : JasperFxAsyncCommand<DescribeEventModelInput>
{
    public DescribeEventModelCommand()
    {
        Usage("Describe the Event Model");
    }

    public override async Task<bool> Execute(DescribeEventModelInput input)
    {
        if (input.MermaidFlag && input.EmSpecFlag)
        {
            Console.WriteLine("--mermaid and --emspec each replace the report with one output, so pass one of them.");
            return false;
        }

        // GH-6084: an export on standard output is for a pipe or a redirect, so nothing else may reach it. Everything
        // the host writes while it is built -- its console logging, Wolverine's discovery, any Spectre.Console
        // output -- goes to standard error instead, and the export alone to the standard output this started with.
        // With --out the export goes to the file, and the console is left as it is. The plain-text report is the same
        // kind of document whenever standard output is redirected, which is when it is chosen: `describe-event-model >
        // model.txt` put the host's log lines ahead of the tree (the Wolverine 7.2 release rehearsal, F13)
        var documentOnStandardOutput = input.OutFlag.IsEmpty() && (input.Exporting || Console.IsOutputRedirected);
        if (!documentOnStandardOutput)
        {
            return await execute(input, Console.Out, toStandardError: false);
        }

        var stdout = Console.Out;
        var ansi = AnsiConsole.Console;
        Console.SetOut(Console.Error);
        AnsiConsole.Console = AnsiConsole.Create(new AnsiConsoleSettings { Out = new AnsiConsoleOutput(Console.Error) });
        try
        {
            return await execute(input, stdout, toStandardError: true);
        }
        finally
        {
            Console.SetOut(stdout);
            AnsiConsole.Console = ansi;
        }
    }

    private static async Task<bool> execute(DescribeEventModelInput input, TextWriter stdout, bool toStandardError)
    {
        // As the event-model command: lightweight bootstrap, the host built but never started
        DynamicCodeBuilder.WithinCodegenCommand = true;

        ConsoleLoggerOptions? console = null;
        var threshold = LogLevel.None;

        try
        {
            using var host = input.BuildHost();

            // A host built before the command ran (WebApplication.CreateBuilder(...).Build() in Program.cs) has a console
            // logger that already holds the real standard output, which Console.SetOut cannot reach. Every console
            // logger reads this one options instance per message, so every level goes to standard error until the
            // export is written.
            if (toStandardError && host.Services.GetService<IOptionsMonitor<ConsoleLoggerOptions>>() is { } monitor)
            {
                console = monitor.CurrentValue;
                threshold = console.LogToStandardErrorThreshold;
                console.LogToStandardErrorThreshold = LogLevel.Trace;
            }

            _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

            var set = await WolverineEventModelExport.AssembleSetAsync(host.Services);
            if (!WolverineEventModelExport.TryLinkSpecifications(ref set, input.SpecsFlag, input.ModelFlag, out var specificationsRead))
            {
                return false;
            }

            EventModelDescriptor model;
            if (input.ModelFlag.IsNotEmpty())
            {
                if (set.Find(input.ModelFlag!) is not { } selected)
                {
                    Console.WriteLine($"This application hosts no Event Model named '{input.ModelFlag}'. It hosts {string.Join(", ", set.Models.Select(x => $"'{x.Name}'"))}.");
                    return false;
                }

                model = selected;
            }
            else
            {
                model = set.Sole ?? set.Collapse();
            }

            var filter = new EventModelReportFilter(input.ChapterFlag, input.DomainFlag, input.HotspotsOnlyFlag);

            // GH-6488: when --specs linked nothing (not given, or no assembly carried a manifest) the report says so,
            // rather than read as an application with no specifications
            string? text = null;
            if (input.Exporting)
            {
                // The same narrowing as the report, applied to the model the diagram or the file is written from
                var narrowed = model with { Slices = filter.Apply(model).ToList() };
                text = input.MermaidFlag ? EventModelMermaid.Render(narrowed) : EventModelEmSpec.Render(narrowed);
            }
            else if (input.OutFlag.IsNotEmpty() || Console.IsOutputRedirected)
            {
                text = EventModelReport.Plain(model, specificationsRead, filter);
            }

            if (input.OutFlag.IsNotEmpty())
            {
                var path = Path.GetFullPath(input.OutFlag!);
                if (Path.GetDirectoryName(path) is { } directory) Directory.CreateDirectory(directory);
                await File.WriteAllTextAsync(path, text);
                Console.WriteLine($"Wrote {(input.MermaidFlag ? "the Mermaid diagram" : input.EmSpecFlag ? "the EM Spec JSON" : "the report")} to {path}");
                return true;
            }

            if (text is not null)
            {
                await stdout.WriteAsync(text);
                await stdout.FlushAsync();
            }
            else
            {
                EventModelReport.Write(AnsiConsole.Console, model, specificationsRead, filter);
            }

            return true;
        }
        finally
        {
            if (console is not null) console.LogToStandardErrorThreshold = threshold;
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }
}
