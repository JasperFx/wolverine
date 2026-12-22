using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AzureServiceBus.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests;

/// <summary>
/// GH-6883. The transport's endpoints are initialized twice when resource setup runs before the host starts
/// (WolverineSystemPart.FindResources(), then InitializeAsync at start up), but Endpoint.Compile() applies the
/// endpoint policies only once. tryBuildSystemEndpoints assigned the system queues' defaults on every pass, so a
/// policy that made the response queue Inline was undone by the second pass while its other settings survived.
/// The host is built but never started, and the placeholder connection string never connects
/// </summary>
public class system_queue_policies_survive_a_second_initialization_6883
{
    [Fact]
    public async Task a_policy_on_the_system_queues_survives_a_second_initialization()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Policies6883";
            opts.UseAzureServiceBus(
                "Endpoint=sb://test.servicebus.windows.net/;SharedAccessKeyName=test;SharedAccessKey=dGVzdA==");
            opts.Policies.Add(new InlineSystemQueues6883());
        });

        using var host = builder.Build();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<AzureServiceBusTransport>();

        await transport.InitializeEndpointsAsync(runtime);
        var replies = transport.Queues.Single(x => x.IsUsedForReplies);
        var retries = transport.Queues.Single(x => x.EndpointName == AzureServiceBusTransport.RetryEndpointName);
        replies.Compile(runtime);
        retries.Compile(runtime);

        replies.Mode.ShouldBe(EndpointMode.Inline);
        replies.Options.AutoDeleteOnIdle.ShouldBe(10.Minutes());
        retries.Mode.ShouldBe(EndpointMode.Inline);

        // The second pass, as the runtime's start up makes after resource setup
        await transport.InitializeEndpointsAsync(runtime);
        replies.Compile(runtime);
        retries.Compile(runtime);

        transport.Queues.Single(x => x.IsUsedForReplies).ShouldBeSameAs(replies);
        replies.Mode.ShouldBe(EndpointMode.Inline);
        replies.MaximumConcurrentCalls.ShouldBe(32);
        replies.Options.AutoDeleteOnIdle.ShouldBe(10.Minutes());
        replies.IsListener.ShouldBeTrue();
        replies.Role.ShouldBe(EndpointRole.System);

        retries.Mode.ShouldBe(EndpointMode.Inline);
        retries.IsListener.ShouldBeTrue();
        retries.Role.ShouldBe(EndpointRole.System);
    }

    [Fact]
    public async Task the_system_queues_still_get_their_defaults_without_a_policy()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.UseWolverine(opts =>
        {
            opts.ServiceName = "Defaults6883";
            opts.UseAzureServiceBus(
                "Endpoint=sb://test.servicebus.windows.net/;SharedAccessKeyName=test;SharedAccessKey=dGVzdA==");
        });

        using var host = builder.Build();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<AzureServiceBusTransport>();

        await transport.InitializeEndpointsAsync(runtime);
        await transport.InitializeEndpointsAsync(runtime);

        var replies = transport.Queues.Single(x => x.IsUsedForReplies);
        replies.Compile(runtime);
        replies.Mode.ShouldBe(EndpointMode.BufferedInMemory);
        replies.Options.AutoDeleteOnIdle.ShouldBe(5.Minutes());

        var retries = transport.Queues.Single(x => x.EndpointName == AzureServiceBusTransport.RetryEndpointName);
        retries.Compile(runtime);
        retries.Mode.ShouldBe(EndpointMode.BufferedInMemory);
    }
}

public class InlineSystemQueues6883 : IEndpointPolicy
{
    public void Apply(Endpoint endpoint, IWolverineRuntime runtime)
    {
        if (endpoint is AzureServiceBusQueue { IsUsedForReplies: true } replies)
        {
            replies.Mode = EndpointMode.Inline;
            replies.MaximumConcurrentCalls = 32;
            replies.Options.AutoDeleteOnIdle = 10.Minutes();
        }

        if (endpoint is AzureServiceBusQueue { EndpointName: AzureServiceBusTransport.RetryEndpointName } retries)
        {
            retries.Mode = EndpointMode.Inline;
        }
    }
}
