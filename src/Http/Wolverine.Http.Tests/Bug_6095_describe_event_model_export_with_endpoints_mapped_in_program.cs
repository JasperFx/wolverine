using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Configuration.EventModeling;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6095: <c>describe-event-model --mermaid</c> / <c>--emspec</c> on standard output, in an application whose
/// Program.cs maps its Wolverine.HTTP endpoints before <c>RunJasperFxCommands</c> hands over to the command. Mapping
/// the endpoints starts the Wolverine runtime and discovers the endpoints, and both log, before the command can move
/// the console logging to standard error. Wolverine reads the process command line when it is registered, so those
/// lines go to standard error from the first one and standard output carries the export alone.
/// </summary>
public class Bug_6095_describe_event_model_export_with_endpoints_mapped_in_program
{
    // What `dotnet App.dll describe-event-model --mermaid` puts in Environment.GetCommandLineArgs()
    private static readonly string[] MermaidOnStandardOutput = ["App.dll", "describe-event-model", "--mermaid"];

    [Fact]
    public async Task standard_output_carries_only_the_mermaid_export()
    {
        var (succeeded, output, error) = await runProgramAsync(MermaidOnStandardOutput, new DescribeEventModelInput { MermaidFlag = true });

        succeeded.ShouldBeTrue(error);
        output.ReplaceLineEndings("\n").ShouldStartWith("---\ntitle: \"export-6095\"\n---\neventmodeling\n");
        output.ShouldContain("cmd Gh6095RenameThing");
        output.ShouldNotContain("info:");

        // Logged while Program.cs mapped the endpoints, and still written -- to standard error
        error.ShouldContain("Found 1 Wolverine HTTP endpoints");
        error.ShouldContain("Exporting Open Telemetry metrics from Wolverine");
    }

    [Fact]
    public async Task standard_output_carries_only_the_emspec_export()
    {
        var (succeeded, output, error) = await runProgramAsync(["App.dll", "describe-event-model", "--emspec"],
            new DescribeEventModelInput { EmSpecFlag = true });

        succeeded.ShouldBeTrue(error);
        output.TrimStart()[0].ShouldBe('{');
        output.ShouldNotContain("info:");
        error.ShouldContain("Found 1 Wolverine HTTP endpoints");
    }

    [Fact]
    public async Task without_an_export_on_the_command_line_program_logs_to_standard_output_as_before()
    {
        // The other side of the fix: any other command line leaves the console logging alone, so the lines Program.cs
        // logs before the command runs reach standard output, which is what the export used to start with
        var (_, output, _) = await runProgramAsync(["App.dll", "describe-event-model", "--mermaid", "--out", "model.mmd"],
            input: null);

        output.ShouldContain("Found 1 Wolverine HTTP endpoints");
    }

    [Theory]
    [InlineData("describe-event-model --mermaid", true)]
    [InlineData("describe-event-model --emspec", true)]
    [InlineData("describe-event-model --chapter Roster --mermaid", true)]
    [InlineData("DESCRIBE-EVENT-MODEL --Mermaid", true)]
    [InlineData("describe-event-model --mermaid --out model.mmd", false)]
    [InlineData("describe-event-model --out model.json --emspec", false)]
    [InlineData("describe-event-model", false)]
    [InlineData("describe --mermaid", false)]
    [InlineData("event-model --mermaid", false)]
    [InlineData("--mermaid describe-event-model", false)]
    [InlineData("", false)]
    public void an_export_on_standard_output_is_read_off_the_command_line(string commandLine, bool expected)
    {
        string[] args = ["App.dll", .. commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        StandardOutputExport.IsRequestedBy(args, outputRedirected: false).ShouldBe(expected);
    }

    // The Wolverine 7.2 release rehearsal (F13): the plain-text report is what describe-event-model writes when standard
    // output is redirected (`describe-event-model > model.txt`), and it is as much a document for the file as an export
    [Theory]
    [InlineData("describe-event-model", true)]
    [InlineData("describe-event-model --hotspots-only", true)]
    [InlineData("describe-event-model --chapter Roster", true)]
    [InlineData("describe-event-model --out model.txt", false)]
    [InlineData("describe-event-model --mermaid --out model.mmd", false)]
    [InlineData("describe-event-model --mermaid", true)]
    [InlineData("scaffold", false)]
    [InlineData("event-model --json model.json", false)]
    public void a_redirected_report_is_a_document_on_standard_output_too(string commandLine, bool expected)
    {
        string[] args = ["App.dll", .. commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        StandardOutputExport.IsRequestedBy(args, outputRedirected: true).ShouldBe(expected);
    }

    [Fact]
    public async Task a_redirected_report_carries_the_report_alone()
    {
        // The command decides by the process's own standard output, which a test cannot redirect after the fact
        Assert.SkipUnless(Console.IsOutputRedirected, "standard output is not redirected in this test run");

        var (succeeded, output, error) = await runProgramAsync(["App.dll", "describe-event-model"], new DescribeEventModelInput());

        succeeded.ShouldBeTrue(error);
        output.ShouldContain("Gh6095RenameThing");
        output.ShouldNotContain("info:");
        error.ShouldContain("Found 1 Wolverine HTTP endpoints");
    }

    /// <summary>
    /// As Program.cs: build the WebApplication, map the Wolverine endpoints, then run the command against the host that
    /// already exists. <paramref name="commandLine" /> stands in for the process's own command line, which is what
    /// AddWolverine reads; a test host cannot change the one it was started with.
    /// </summary>
    private static async Task<(bool Succeeded, string Out, string Error)> runProgramAsync(string[] commandLine, DescribeEventModelInput? input)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var (originalOut, originalError) = (Console.Out, Console.Error);
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var builder = WebApplication.CreateBuilder([]);

            // The console logger at Information, as a new application has it
            builder.Logging.ClearProviders();
            builder.Logging.AddConsole().SetMinimumLevel(LogLevel.Information);

            // What UseWolverine below does with Environment.GetCommandLineArgs() in a real process
            StandardOutputExport.RouteConsoleLoggingToStandardError(builder.Services, commandLine);

            builder.Host.UseWolverine(opts =>
            {
                opts.ServiceName = "export-6095";
                opts.Durability.Mode = DurabilityMode.MediatorOnly;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6095RenameThingHandler));
                opts.Discovery.IncludeAssembly(typeof(Bug_6095_describe_event_model_export_with_endpoints_mapped_in_program).Assembly);
            });
            builder.Services.AddWolverineHttp();

            var app = builder.Build();
            app.MapWolverineEndpoints(opts => opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not the GH-6095 endpoint", type => type != typeof(Gh6095Endpoint))));

            if (input is null)
            {
                await app.DisposeAsync();
                return (true, stdout.ToString(), stderr.ToString());
            }

            input.HostBuilder = new PreBuilt(app);

            // The command disposes the host when it is done, which flushes the console logger
            var succeeded = await new DescribeEventModelCommand().Execute(input);
            return (succeeded, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    /// <summary>An <see cref="IHostBuilder" /> over a host that is already built, the way JasperFx runs a command against a WebApplication.</summary>
    private sealed class PreBuilt(IHost host) : IHostBuilder
    {
        public IDictionary<object, object> Properties { get; } = new Dictionary<object, object>();
        public IHost Build() => host;
        public IHostBuilder ConfigureAppConfiguration(Action<HostBuilderContext, IConfigurationBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureContainer<TContainerBuilder>(Action<HostBuilderContext, TContainerBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureHostConfiguration(Action<IConfigurationBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureServices(Action<HostBuilderContext, IServiceCollection> configureDelegate) => this;
        public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(IServiceProviderFactory<TContainerBuilder> factory) where TContainerBuilder : notnull => this;
        public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(Func<HostBuilderContext, IServiceProviderFactory<TContainerBuilder>> factory) where TContainerBuilder : notnull => this;
    }
}

public record Gh6095RenameThing(Guid Id, string Name);

public record Gh6095ThingRenamed(Guid Id, string Name);

public static class Gh6095RenameThingHandler
{
    public static Gh6095ThingRenamed Handle(Gh6095RenameThing command) => new(command.Id, command.Name);
}

public static class Gh6095Endpoint
{
    [WolverineGet("/gh6095/things")]
    public static string Get() => "things";
}
