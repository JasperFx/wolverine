using System.Text.Json;
using JasperFx.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling;
using CoreTests.Acceptance.EventModel6007;
using Xunit;

namespace CoreTests.Acceptance;

/// <summary>
/// GH-6084: <c>describe-event-model --mermaid</c> / <c>--emspec</c> put the export alone on standard output, with the
/// host's logging on standard error, so a redirect or a pipe gets a file that parses; <c>--out</c> writes the export
/// alone to a file.
/// </summary>
public class Bug_6084_describe_event_model_export_alone : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("wolverine-6084-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
            // the temp folder is the OS's to clear
        }
    }

    // The console logger at Information, as an application's default host has it, so the build logs to the console
    private static IHostBuilder hostBuilder() => Host.CreateDefaultBuilder()
        .ConfigureLogging(x => x.AddConsole().SetMinimumLevel(LogLevel.Information))
        .UseWolverine(opts =>
        {
            opts.ServiceName = "export-6084";
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RenameThingHandler));
        });

    private static async Task<(bool Succeeded, string Out, string Error)> runAsync(DescribeEventModelInput input)
        => await runAsync(() => input);

    private static async Task<(bool Succeeded, string Out, string Error)> runAsync(Func<DescribeEventModelInput> input)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var (originalOut, originalError) = (Console.Out, Console.Error);
        Console.SetOut(stdout);
        Console.SetError(stderr);
        try
        {
            var succeeded = await new DescribeEventModelCommand().Execute(input());
            return (succeeded, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(originalOut);
            Console.SetError(originalError);
        }
    }

    [Fact]
    public async Task mermaid_on_standard_output_starts_with_its_header()
    {
        var (succeeded, output, error) = await runAsync(new DescribeEventModelInput { HostBuilder = hostBuilder(), MermaidFlag = true });

        succeeded.ShouldBeTrue(error);
        output.ReplaceLineEndings("\n").ShouldStartWith("---\ntitle: \"export-6084\"\n---\neventmodeling\n");
        output.ShouldContain("cmd RenameThing");
    }

    [Fact]
    public async Task a_host_built_before_the_command_logs_to_standard_error_too()
    {
        // As WebApplication.CreateBuilder(args).Build() in Program.cs: the host, and its console logger holding the
        // standard output of the moment, exist before the command runs
        var (succeeded, output, error) = await runAsync(() =>
        {
            var host = hostBuilder().Build();
            _ = host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Program");
            return new DescribeEventModelInput { HostBuilder = new PreBuilt(host), MermaidFlag = true };
        });

        succeeded.ShouldBeTrue(error);
        output.ReplaceLineEndings("\n").ShouldStartWith("---\ntitle: \"export-6084\"\n---\neventmodeling\n");
        error.ShouldContain("HandlerDiscovery");
    }

    /// <summary>An <see cref="IHostBuilder" /> over a host that is already built, the way JasperFx runs a command against a WebApplication.</summary>
    private sealed class PreBuilt(IHost host) : IHostBuilder
    {
        public IDictionary<object, object> Properties { get; } = new Dictionary<object, object>();
        public IHost Build() => host;
        public IHostBuilder ConfigureAppConfiguration(Action<HostBuilderContext, Microsoft.Extensions.Configuration.IConfigurationBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureContainer<TContainerBuilder>(Action<HostBuilderContext, TContainerBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureHostConfiguration(Action<Microsoft.Extensions.Configuration.IConfigurationBuilder> configureDelegate) => this;
        public IHostBuilder ConfigureServices(Action<HostBuilderContext, Microsoft.Extensions.DependencyInjection.IServiceCollection> configureDelegate) => this;
        public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(Microsoft.Extensions.DependencyInjection.IServiceProviderFactory<TContainerBuilder> factory) where TContainerBuilder : notnull => this;
        public IHostBuilder UseServiceProviderFactory<TContainerBuilder>(Func<HostBuilderContext, Microsoft.Extensions.DependencyInjection.IServiceProviderFactory<TContainerBuilder>> factory) where TContainerBuilder : notnull => this;
    }

    [Fact]
    public async Task emspec_on_standard_output_is_json_from_the_first_byte()
    {
        var (succeeded, output, error) = await runAsync(new DescribeEventModelInput { HostBuilder = hostBuilder(), EmSpecFlag = true });

        succeeded.ShouldBeTrue(error);
        output[0].ShouldBe('{');
        using var json = JsonDocument.Parse(output);
        json.RootElement.ValueKind.ShouldBe(JsonValueKind.Object);
    }

    [Fact]
    public async Task out_writes_the_mermaid_diagram_alone_to_the_file()
    {
        var path = Path.Combine(_root, "model.mmd");
        var (succeeded, _, error) = await runAsync(new DescribeEventModelInput { HostBuilder = hostBuilder(), MermaidFlag = true, OutFlag = path });

        succeeded.ShouldBeTrue(error);
        var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        text.ReplaceLineEndings("\n").ShouldStartWith("---\ntitle: \"export-6084\"\n---\neventmodeling\n");
        text.ShouldContain("cmd RenameThing");
    }

    [Fact]
    public async Task out_writes_the_emspec_json_alone_to_the_file()
    {
        var path = Path.Combine(_root, "nested", "model.emspec.json");
        var (succeeded, _, error) = await runAsync(new DescribeEventModelInput { HostBuilder = hostBuilder(), EmSpecFlag = true, OutFlag = path });

        succeeded.ShouldBeTrue(error);
        var text = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        text[0].ShouldBe('{');
        using var json = JsonDocument.Parse(text);
        json.RootElement.ValueKind.ShouldBe(JsonValueKind.Object);
    }

    [Fact]
    public async Task out_without_an_export_writes_the_plain_report()
    {
        var path = Path.Combine(_root, "model.txt");
        var (succeeded, _, error) = await runAsync(new DescribeEventModelInput { HostBuilder = hostBuilder(), OutFlag = path });

        succeeded.ShouldBeTrue(error);
        (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ShouldContain("Event Model 'export-6084'");
    }
}
