using GreeterProtoFirstGrpc.Server;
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
using Xunit;

namespace Wolverine.Grpc.Tests;

/// <summary>
/// GH-6422, the gRPC side of GH-6419. An application with Wolverine gRPC services, in the Production profile
/// (TypeLoadMode.Static) and without its generated code, stopped every command but <c>codegen</c> -- <c>help</c>
/// included -- with <see cref="MissingPreBuiltTypesException" />: <c>MapWolverineGrpcServices()</c> asserted the
/// pre-built service types in Program.cs, before <c>RunJasperFxCommands()</c> had chosen a command. The check now runs
/// when Wolverine starts, and a service whose generated type is missing is not mapped, since it could never serve.
///
/// <para>Each test drives the application the way Program.cs does: build, map the services, then hand the args to
/// <c>RunJasperFxCommands()</c>. In the serial collection because <c>describe-routing</c> and <c>codegen</c> turn on
/// the process-wide <see cref="DynamicCodeBuilder.WithinCodegenCommand" />.</para>
/// </summary>
[Collection(GrpcSerialTestsCollection.Name)]
public class Bug_6422_cli_commands_in_production_with_grpc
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

        // The gRPC check, not the handler one
        ex.Message.ShouldContain("Wolverine.Grpc is running in TypeLoadMode.Static");
        ex.Message.ShouldContain(typeof(GreeterGrpcService).Assembly.GetName().Name!);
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

    // As Program.cs does in a real process, where JasperFxEnvironment.AutoStartHost is off. Something else in the test
    // process (Alba, a WebApplicationFactory fixture) may have turned it on, and with it on RunJasperFxCommands() starts
    // the host before any command runs -- a real start, which rightly fails here.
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

            // No handlers, so the only pre-built types this application is missing are the gRPC service's
            opts.Discovery.DisableConventionalDiscovery();

            // The proto-first Greeter sample, which has no pre-generated code
            opts.ApplicationAssembly = typeof(GreeterGrpcService).Assembly;
        });

        builder.Services.AddGrpc();
        builder.Services.AddWolverineGrpc();

        var app = builder.Build();
        app.UseRouting();
        app.MapWolverineGrpcServices();

        return app;
    }
}
