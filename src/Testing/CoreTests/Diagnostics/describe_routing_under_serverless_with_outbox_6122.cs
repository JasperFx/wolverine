using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Transports.Local;
using Xunit;

namespace CoreTests.Diagnostics;

/// <summary>
/// GH-6122. Under <see cref="DurabilityMode.ServerlessWithOutbox" /> a locally handled message routes to the
/// durability pass inbox (<c>local://durable</c>) at run time. <c>describe-routing</c> and <c>describe</c> start the
/// host lightweight, which never reached that branch, so they described no routes at all.
/// </summary>
public class describe_routing_under_serverless_with_outbox_6122
{
    private static readonly Uri PassInbox = TransportConstants.DurableLocalUri;

    private static void configure(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
        opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ServerlessHandler6122));
    }

    private static async Task<IHost> startForDiagnosticsAsync(Action<WolverineOptions> configure)
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            return await Host.CreateDefaultBuilder()
                .UseWolverine(configure)
                .StartAsync(TestContext.Current.CancellationToken);
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }

    private static Uri[] describedRoutesFor(IHost host, Type messageType)
    {
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        WolverineSystemPart.WithinDescription = true;
        try
        {
            return runtime.RoutingFor(messageType).Routes.Select(x => x.Describe().Endpoint).ToArray();
        }
        finally
        {
            WolverineSystemPart.WithinDescription = false;
        }
    }

    [Fact]
    public async Task a_locally_handled_message_describes_the_route_to_the_durability_pass_inbox()
    {
        using var host = await startForDiagnosticsAsync(configure);

        describedRoutesFor(host, typeof(ServerlessMessage6122)).ShouldBe([PassInbox]);
    }

    [Fact]
    public async Task explain_shows_local_routing_producing_the_pass_inbox_route()
    {
        using var host = await startForDiagnosticsAsync(configure);
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();

        WolverineSystemPart.WithinDescription = true;
        try
        {
            var explanation = runtime.ExplainRoutingFor(typeof(ServerlessMessage6122));

            explanation.Steps.Single(x => x.Source.Name == "LocalRouting").Produced.Select(x => x.Endpoint)
                .ShouldBe([PassInbox]);
            explanation.FinalRoutes.Select(x => x.Endpoint).ShouldBe([PassInbox]);
        }
        finally
        {
            WolverineSystemPart.WithinDescription = false;
        }
    }

    [Fact]
    public async Task an_explicit_rule_to_a_local_queue_describes_one_route_to_the_pass_inbox()
    {
        using var host = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.PublishMessage<ServerlessMessage6122>().ToLocalQueue("explicit");
        });

        describedRoutesFor(host, typeof(ServerlessMessage6122)).ShouldBe([PassInbox]);
    }

    [Fact]
    public async Task with_the_local_routing_convention_turned_off_nothing_is_described_as_at_run_time()
    {
        using var host = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.Policies.DisableConventionalLocalRouting();
        });

        describedRoutesFor(host, typeof(ServerlessMessage6122)).ShouldBeEmpty();
    }

    [Fact]
    public async Task the_local_queues_are_gone_as_at_run_time()
    {
        using var host = await startForDiagnosticsAsync(configure);

        host.Services.GetRequiredService<IWolverineRuntime>().Options.Transports
            .OfType<LocalTransport>().ShouldBeEmpty();
    }

    [Fact]
    public async Task the_described_pass_inbox_refuses_to_send()
    {
        using var host = await startForDiagnosticsAsync(configure);
        var runtime = (WolverineRuntime)host.Services.GetRequiredService<IWolverineRuntime>();

        var envelope = new Envelope(new ServerlessMessage6122());

        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await runtime.PassInbox!.StoreAndForwardAsync(envelope));
        await Should.ThrowAsync<InvalidOperationException>(async () =>
            await runtime.PassInbox!.EnqueueOutgoingAsync(envelope));
    }

    [Fact]
    public async Task describe_starts_lightweight_and_shows_the_pass_inbox_route()
    {
        // `describe` (WolverineSystemPart) builds the host without starting it, then starts the runtime lightweight
        using var host = Host.CreateDefaultBuilder().UseWolverine(configure).Build();
        await host.Services.GetRequiredService<IWolverineRuntime>().As<WolverineRuntime>().StartLightweightAsync();

        describedRoutesFor(host, typeof(ServerlessMessage6122)).ShouldBe([PassInbox]);
    }
}

public record ServerlessMessage6122;

public class ServerlessHandler6122
{
    public void Handle(ServerlessMessage6122 message)
    {
    }
}
