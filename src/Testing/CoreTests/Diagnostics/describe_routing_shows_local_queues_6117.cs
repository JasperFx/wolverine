using JasperFx.CodeGeneration;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Diagnostics;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports.Local;
using Xunit;

namespace CoreTests.Diagnostics;

/// <summary>
/// GH-6117. <c>wolverine-diagnostics describe-routing</c> and <c>describe</c> start the host in metadata-only mode
/// (<see cref="DynamicCodeBuilder.WithinCodegenCommand"/>), which runs no transports. A locally handled message must
/// still show the local queue(s) it is routed to when the application really runs, and <c>--explain</c> must show
/// LocalRouting matching.
/// </summary>
public class describe_routing_shows_local_queues_6117
{
    private static void configure(WolverineOptions opts)
    {
        opts.Discovery.DisableConventionalDiscovery()
            .IncludeType(typeof(SingleHandler6117))
            .IncludeType(typeof(FirstHandler6117))
            .IncludeType(typeof(SecondHandler6117));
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
            return runtime.RoutingFor(messageType).Routes.Select(x => x.Describe().Endpoint).OrderBy(x => x.ToString()).ToArray();
        }
        finally
        {
            WolverineSystemPart.WithinDescription = false;
        }
    }

    private static Uri queueFor(Type handlerType) =>
        new($"local://{LocalTransport.QueueNameForHandlerType(handlerType)}");

    [Fact]
    public async Task a_message_with_one_handler_type_routes_to_its_local_queue()
    {
        using var host = await startForDiagnosticsAsync(configure);

        describedRoutesFor(host, typeof(SingleMessage6117))
            .ShouldBe([new Uri("local://coretests.diagnostics.singlemessage6117")]);
    }

    [Fact]
    public async Task a_message_with_several_handler_types_routes_to_one_queue_per_handler_type()
    {
        using var host = await startForDiagnosticsAsync(configure);

        describedRoutesFor(host, typeof(SharedMessage6117))
            .ShouldBe(new[] { queueFor(typeof(FirstHandler6117)), queueFor(typeof(SecondHandler6117)) }
                .OrderBy(x => x.ToString()).ToArray());
    }

    [Fact]
    public async Task queues_named_by_handler_type_are_described_too()
    {
        using var host = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.Policies.ConfigureConventionalLocalRouting().NameQueuesByHandlerType();
        });

        describedRoutesFor(host, typeof(SingleMessage6117)).ShouldBe([queueFor(typeof(SingleHandler6117))]);
    }

    [Fact]
    public async Task described_routes_are_the_routes_the_running_application_gets()
    {
        using var running = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                configure(opts);
                opts.Policies.UseDurableLocalQueues();
            })
            .StartAsync(TestContext.Current.CancellationToken);

        using var described = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.Policies.UseDurableLocalQueues();
        });

        foreach (var messageType in new[] { typeof(SingleMessage6117), typeof(SharedMessage6117) })
        {
            var expected = running.GetRuntime().RoutingFor(messageType).Routes
                .Select(x => x.Describe().Endpoint).OrderBy(x => x.ToString()).ToArray();

            expected.ShouldNotBeEmpty();
            describedRoutesFor(described, messageType).ShouldBe(expected);
        }
    }

    [Fact]
    public async Task explain_shows_local_routing_matching()
    {
        using var host = await startForDiagnosticsAsync(configure);
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();

        WolverineSystemPart.WithinDescription = true;
        try
        {
            var explanation = runtime.ExplainRoutingFor(typeof(SingleMessage6117));

            var local = explanation.Steps.Single(x => x.Source.Name == "LocalRouting");
            local.Produced.Select(x => x.Endpoint)
                .ShouldBe([new Uri("local://coretests.diagnostics.singlemessage6117")]);

            explanation.FinalRoutes.Select(x => x.Endpoint)
                .ShouldBe([new Uri("local://coretests.diagnostics.singlemessage6117")]);
        }
        finally
        {
            WolverineSystemPart.WithinDescription = false;
        }
    }

    [Fact]
    public async Task describe_starts_lightweight_and_shows_the_local_queues()
    {
        // `describe` (WolverineSystemPart) builds the host without starting it, then starts the runtime lightweight
        using var host = Host.CreateDefaultBuilder().UseWolverine(configure).Build();
        var runtime = host.GetRuntime();
        await runtime.StartLightweightAsync();

        describedRoutesFor(host, typeof(SingleMessage6117))
            .ShouldBe([new Uri("local://coretests.diagnostics.singlemessage6117")]);
    }

    [Fact]
    public async Task the_described_queue_has_the_endpoint_policies_applied()
    {
        using var host = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.Policies.UseDurableLocalQueues();
        });

        var queue = host.GetRuntime().Options.Transports
            .GetOrCreateEndpoint(new Uri("local://coretests.diagnostics.singlemessage6117"));

        queue.Mode.ShouldBe(EndpointMode.Durable);
    }

    [Fact]
    public async Task resolution_tells_the_local_routing_convention_from_an_explicit_local_queue()
    {
        using var host = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.LocalQueueFor<ExplicitMessage6117>().Sequential();
        });

        var options = host.GetRuntime().Options;
        var conventional = new Uri("local://coretests.diagnostics.singlemessage6117");

        WolverineDiagnosticsCommand.DetermineResolutionMethod(typeof(SingleMessage6117), conventional, true, options)
            .ShouldBe("Local handler convention");

        var explicitQueue = new Uri("local://coretests.diagnostics.explicitmessage6117");
        describedRoutesFor(host, typeof(ExplicitMessage6117)).ShouldBe([explicitQueue]);
        WolverineDiagnosticsCommand.DetermineResolutionMethod(typeof(ExplicitMessage6117), explicitQueue, true, options)
            .ShouldBe("Explicit local routing");
    }

    [Fact]
    public async Task an_explicit_queue_for_a_message_with_several_handler_types_does_not_make_their_routes_explicit()
    {
        // With several handler types, LocalQueueFor<T>() configures the message type's queue, which nothing routes
        // to. The routes go to the handler types' queues by convention
        using var host = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.LocalQueueFor<SharedMessage6117>().Sequential();
        });

        var options = host.GetRuntime().Options;
        foreach (var route in describedRoutesFor(host, typeof(SharedMessage6117)))
        {
            WolverineDiagnosticsCommand.DetermineResolutionMethod(typeof(SharedMessage6117), route, true, options)
                .ShouldBe("Local handler convention");
        }
    }

    [Fact]
    public async Task an_async_extension_that_chooses_mediator_only_leaves_no_local_routes()
    {
        using var host = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.Services.AddAsyncWolverineExtension<ChoosesMediatorOnly6117>();
        });

        describedRoutesFor(host, typeof(SingleMessage6117)).ShouldBeEmpty();
        host.GetRuntime().Options.Durability.Mode.ShouldBe(DurabilityMode.MediatorOnly);
    }

    [Fact]
    public async Task an_async_extension_sees_the_application_mode_and_the_lightweight_start_stays_mediator_only()
    {
        var extension = new RecordsMode6117();
        using var host = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Services.AddSingleton<IAsyncWolverineExtension>(extension);
        });

        extension.Seen.ShouldBe(DurabilityMode.Solo);
        host.GetRuntime().Options.Durability.Mode.ShouldBe(DurabilityMode.MediatorOnly);
        describedRoutesFor(host, typeof(SingleMessage6117))
            .ShouldBe([new Uri("local://coretests.diagnostics.singlemessage6117")]);
    }

    [Fact]
    public async Task a_mediator_only_application_still_has_no_local_routes()
    {
        // MediatorOnly runs no local queues at run time, so describing it must not invent any
        using var host = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
        });

        describedRoutesFor(host, typeof(SingleMessage6117)).ShouldBeEmpty();
    }

    [Fact]
    public async Task an_application_with_local_routing_disabled_still_has_no_local_routes()
    {
        using var host = await startForDiagnosticsAsync(opts =>
        {
            configure(opts);
            opts.Policies.DisableConventionalLocalRouting();
        });

        describedRoutesFor(host, typeof(SingleMessage6117)).ShouldBeEmpty();
    }
}

public class ChoosesMediatorOnly6117 : IAsyncWolverineExtension
{
    public ValueTask Configure(WolverineOptions options)
    {
        options.Durability.Mode = DurabilityMode.MediatorOnly;
        return ValueTask.CompletedTask;
    }
}

public class RecordsMode6117 : IAsyncWolverineExtension
{
    public DurabilityMode? Seen { get; private set; }

    public ValueTask Configure(WolverineOptions options)
    {
        Seen = options.Durability.Mode;
        return ValueTask.CompletedTask;
    }
}

public record SingleMessage6117;

public record SharedMessage6117;

public record ExplicitMessage6117;

public static class SingleHandler6117
{
    public static void Handle(SingleMessage6117 message)
    {
    }

    public static void Handle(ExplicitMessage6117 message)
    {
    }
}

public static class FirstHandler6117
{
    public static void Handle(SharedMessage6117 message)
    {
    }
}

public static class SecondHandler6117
{
    public static void Handle(SharedMessage6117 message)
    {
    }
}
