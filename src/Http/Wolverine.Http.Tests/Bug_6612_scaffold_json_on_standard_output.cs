using System.Text.Json;
using JasperFx.Events.EventModeling;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Configuration.EventModeling;
using Wolverine.Configuration.EventModeling.Scaffolding;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6612: <c>scaffold --json</c> (and <c>--dry-run --json</c>) wrote the host's own console logging to standard output
/// ahead of the JSON document -- <c>info:</c> lines from the HTTP endpoint discovery and the handler discovery -- so a
/// tool had to look for the first <c>{</c>. Standard output now carries the JSON alone and parses whole: Wolverine moves
/// the console logging to standard error from the first line when it reads <c>--json</c> off the process's command line,
/// and the command moves everything else written to the console while it builds the host.
/// </summary>
public class Bug_6612_scaffold_json_on_standard_output
{
    private const string ServiceName = "scaffold-6612";

    private static void declare(EventModelBuilder m)
    {
        // Name-only types, so the dry run reads no source files
        m.Command("Gh6612RegisterThing").TriggeredBy(TriggerKind.Http).StartsStream("Gh6612Thing").Emits("Gh6612ThingRegistered");
    }

    [Fact]
    public async Task standard_output_is_the_json_alone_when_program_logs_before_the_command()
    {
        var (succeeded, output, error) = await runProgramAsync(["App.dll", "scaffold", "--dry-run", "--json"],
            new ScaffoldInput { JsonFlag = true, DryRunFlag = true, OutputFlag = scratch() });

        succeeded.ShouldBeTrue(error);

        // The whole of standard output is one JSON document
        using var document = JsonDocument.Parse(output);
        document.RootElement.GetProperty("model").GetString().ShouldBe(ServiceName);
        document.RootElement.GetProperty("dryRun").GetBoolean().ShouldBeTrue();
        document.RootElement.GetProperty("files").GetArrayLength().ShouldBeGreaterThan(0);

        // Logged while Program.cs mapped the endpoints, and still written -- to standard error
        output.ShouldNotContain("info:");
        error.ShouldContain("Found 1 Wolverine HTTP endpoints");
    }

    [Fact]
    public async Task standard_output_is_the_json_alone_when_the_command_builds_the_host()
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var (originalOut, originalError) = (Console.Out, Console.Error);
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var input = new ScaffoldInput { JsonFlag = true, DryRunFlag = true, OutputFlag = scratch() };
            input.HostBuilder = Host.CreateDefaultBuilder()
                .ConfigureLogging(x => x.ClearProviders().AddConsole().SetMinimumLevel(LogLevel.Information))
                .UseWolverine(opts =>
                {
                    opts.ServiceName = ServiceName;
                    opts.Durability.Mode = DurabilityMode.MediatorOnly;
                    opts.Discovery.DisableConventionalDiscovery();
                    opts.Services.AddEventModel(ServiceName, declare);

                    // Written while the command builds the host, as an application's own startup code might
                    opts.Services.AddSingleton<IWolverineExtension, NoisyExtension>();
                });

            var succeeded = await new ScaffoldCommand().Execute(input);
            succeeded.ShouldBeTrue(stderr.ToString());

            using var document = JsonDocument.Parse(stdout.ToString());
            document.RootElement.GetProperty("model").GetString().ShouldBe(ServiceName);

            stderr.ToString().ShouldContain(NoisyExtension.Noise);
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    [Theory]
    [InlineData("scaffold --json", true)]
    [InlineData("scaffold --dry-run --json", true)]
    [InlineData("scaffold --pending-specs --JSON", true)]
    [InlineData("SCAFFOLD --json", true)]
    [InlineData("write-specs board.json --json", true)]
    [InlineData("scaffold", false)]
    [InlineData("scaffold --dry-run", false)]
    [InlineData("write-specs board.json", false)]
    [InlineData("--json scaffold", false)]
    [InlineData("event-model --json model.json", false)]
    [InlineData("describe-event-model --mermaid", true)]
    public void a_json_document_on_standard_output_is_read_off_the_command_line(string commandLine, bool expected)
    {
        string[] args = ["App.dll", .. commandLine.Split(' ', StringSplitOptions.RemoveEmptyEntries)];
        StandardOutputExport.IsRequestedBy(args).ShouldBe(expected);
    }

    private static string scratch() => Path.Combine(Path.GetTempPath(), "wolverine-scaffold-6612", Guid.NewGuid().ToString("N"));

    /// <summary>
    /// As Program.cs: build the WebApplication, map the Wolverine endpoints, then run the command against the host that
    /// already exists. <paramref name="commandLine" /> stands in for the process's own command line, which is what
    /// AddWolverine reads; a test host cannot change the one it was started with.
    /// </summary>
    private static async Task<(bool Succeeded, string Out, string Error)> runProgramAsync(string[] commandLine, ScaffoldInput input)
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
                opts.ServiceName = ServiceName;
                opts.Durability.Mode = DurabilityMode.MediatorOnly;
                opts.Discovery.DisableConventionalDiscovery();
                opts.Services.AddEventModel(ServiceName, declare);
            });
            builder.Services.AddWolverineHttp();

            var app = builder.Build();
            app.MapWolverineEndpoints(opts => opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not the GH-6612 endpoint", type => type != typeof(Gh6612Endpoint))));

            input.HostBuilder = new PreBuilt(app);

            // The command disposes the host when it is done, which flushes the console logger
            var succeeded = await new ScaffoldCommand().Execute(input);
            return (succeeded, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    private sealed class NoisyExtension : IWolverineExtension
    {
        public const string Noise = "GH-6612 startup noise";

        public void Configure(WolverineOptions options) => Console.WriteLine(Noise);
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

public static class Gh6612Endpoint
{
    [WolverineGet("/gh6612/things")]
    public static string Get() => "things";
}
