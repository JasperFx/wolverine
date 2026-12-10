using JasperFx;
using JasperFx.CodeGeneration;
using JasperFx.CommandLine;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Runtime.Handlers;

namespace Wolverine.Http.Tests;

/// <summary>
/// GH-6419. An application using Wolverine.HTTP, in the Production profile (TypeLoadMode.Static) and without its
/// generated code, stopped every command but <c>codegen</c> -- <c>help</c> included -- with
/// <see cref="MissingPreBuiltTypesException" />, because <c>MapWolverineEndpoints()</c> asserted the pre-built
/// endpoint types in Program.cs, before <c>RunJasperFxCommands()</c> had chosen a command. The check now runs when
/// Wolverine starts, as the handler check always has.
///
/// <para>Each test drives the application the way Program.cs does: build, map the endpoints, then hand the args to
/// <c>RunJasperFxCommands()</c>. Deliberately not an IntegrationContext, and the one endpoint is excluded from every
/// other host's discovery, for the reason aot_roots_for_http_metadata_and_side_effects gives.</para>
/// </summary>
public class Bug_6419_cli_commands_in_production_with_http
{
    [Fact]
    public async Task help_runs_without_the_generated_code()
    {
        await using var app = buildApplication();

        (await runCommand(app, "help")).ShouldBe(0);
    }

    [Fact]
    public async Task describe_routing_runs_without_the_generated_code()
    {
        await using var app = buildApplication();

        (await runCommand(app, "wolverine-diagnostics", "describe-routing", "--all")).ShouldBe(0);

        // The command turns the codegen flag on for its own run only
        DynamicCodeBuilder.WithinCodegenCommand.ShouldBeFalse();
    }

    [Fact]
    public async Task a_real_start_still_fails_without_the_generated_code()
    {
        await using var app = buildApplication();

        var ex = await Should.ThrowAsync<MissingPreBuiltTypesException>(() => app.StartAsync());

        // The HTTP check, naming the route, not the handler one
        ex.Message.ShouldContain("Wolverine.Http is running in TypeLoadMode.Static");
        ex.Message.ShouldContain("/gh6419/ping");
    }

    [Fact]
    public async Task codegen_still_works()
    {
        // What JasperFx's DynamicCodeBuilder static constructor does when "codegen" is on the process's command line,
        // which a test runner's never has
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            await using var app = buildApplication();

            (await runCommand(app, "codegen", "preview")).ShouldBe(0);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    // As Program.cs does in a real process. Alba turns JasperFxEnvironment.AutoStartHost on for the whole test process
    // (so that WebApplicationFactory gets a started host), and with it on RunJasperFxCommands() starts the host before
    // any command runs -- which is a real start, and rightly fails here. A real command line process has it off.
    private static async Task<int> runCommand(WebApplication app, params string[] args)
    {
        var autoStart = JasperFxEnvironment.AutoStartHost;
        JasperFxEnvironment.AutoStartHost = false;
        try
        {
            return await app.RunJasperFxCommands(args);
        }
        finally
        {
            JasperFxEnvironment.AutoStartHost = autoStart;
        }
    }

    private static WebApplication buildApplication()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            // A plain `dotnet run` with no launch settings
            EnvironmentName = Environments.Production
        });

        builder.WebHost.UseTestServer();

        builder.Host.UseWolverine(opts =>
        {
            // The 7.0 Production default (TypeLoadMode.Static), which Wolverine otherwise leaves alone under a test runner
            opts.ApplyProductionCodeGenerationUnderTestRunner = true;

            opts.Durability.Mode = DurabilityMode.MediatorOnly;

            // No handlers, so the only pre-built types this application is missing are the endpoint's
            opts.Discovery.DisableConventionalDiscovery();

            // Explicit, not inferred: Static mode looks for the pre-built types in the application assembly, and
            // this test assembly has none for the endpoint below
            opts.ApplicationAssembly = typeof(Bug_6419_cli_commands_in_production_with_http).Assembly;
        });

        builder.Services.AddWolverineHttp();

        var app = builder.Build();

        app.MapWolverineEndpoints(opts =>
            opts.CustomizeHttpEndpointDiscovery(q =>
                q.Excludes.WithCondition("Not a GH-6419 endpoint", type => type != typeof(Gh6419Endpoint))));

        return app;
    }
}

public static class Gh6419Endpoint
{
    [WolverineGet("/gh6419/ping")]
    public static string Get() => "pong";
}
