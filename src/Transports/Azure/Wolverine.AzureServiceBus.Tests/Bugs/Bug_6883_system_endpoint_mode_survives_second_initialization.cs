using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AzureServiceBus.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests.Bugs;

/// <summary>
/// GH-6883. tryBuildSystemEndpoints runs twice during a normal startup: resource setup calls
/// InitializeEndpointsAsync, then the runtime calls InitializeAsync. Endpoint.Compile applies
/// IEndpointPolicy only once, so re-assigning the system queue defaults on the second pass
/// silently undid a policy that made the response or retry queue Inline. No broker is needed:
/// the host is built and never started.
/// </summary>
public class Bug_6883_system_endpoint_mode_survives_second_initialization
{
    private const string PlaceholderConnectionString =
        "Endpoint=sb://test.servicebus.windows.net/;SharedAccessKeyName=test;SharedAccessKey=dGVzdA==";

    [Fact]
    public async Task reply_queue_policy_survives_a_second_initialization()
    {
        using var host = buildHost(opts => opts.Policies.Add(new InlineReplies()));
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<AzureServiceBusTransport>();

        await transport.InitializeEndpointsAsync(runtime);
        var replies = replyQueue(transport);
        replies.Compile(runtime);
        replies.Mode.ShouldBe(EndpointMode.Inline);
        replies.MaximumConcurrentCalls.ShouldBe(32);

        await transport.InitializeEndpointsAsync(runtime);
        replies.Compile(runtime);

        replies.Mode.ShouldBe(EndpointMode.Inline);
        replies.MaximumConcurrentCalls.ShouldBe(32);
    }

    [Fact]
    public async Task system_queues_keep_the_buffered_default_across_repeated_initialization()
    {
        using var host = buildHost();
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<AzureServiceBusTransport>();

        await transport.InitializeEndpointsAsync(runtime);
        var replies = replyQueue(transport);
        var retries = retryQueue(transport);
        replies.Compile(runtime);
        retries.Compile(runtime);

        replies.Mode.ShouldBe(EndpointMode.BufferedInMemory);
        retries.Mode.ShouldBe(EndpointMode.BufferedInMemory);
        replies.Options.AutoDeleteOnIdle.ShouldBe(5.Minutes());

        await transport.InitializeEndpointsAsync(runtime);
        replies.Compile(runtime);
        retries.Compile(runtime);

        replies.Mode.ShouldBe(EndpointMode.BufferedInMemory);
        retries.Mode.ShouldBe(EndpointMode.BufferedInMemory);
        replies.Options.AutoDeleteOnIdle.ShouldBe(5.Minutes());
    }

    [Fact]
    public async Task retry_queue_policy_survives_a_second_initialization()
    {
        using var host = buildHost(opts => opts.Policies.Add(new InlineRetries()));
        var runtime = host.Services.GetRequiredService<IWolverineRuntime>();
        var transport = runtime.Options.Transports.GetOrCreate<AzureServiceBusTransport>();

        await transport.InitializeEndpointsAsync(runtime);
        var retries = retryQueue(transport);
        retries.Compile(runtime);
        retries.Mode.ShouldBe(EndpointMode.Inline);

        await transport.InitializeEndpointsAsync(runtime);
        retries.Compile(runtime);

        retries.Mode.ShouldBe(EndpointMode.Inline);
    }

    private static IHost buildHost(Action<WolverineOptions>? configure = null)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6883";
                opts.UseAzureServiceBus(PlaceholderConnectionString);
                configure?.Invoke(opts);
            }).Build();
    }

    private static AzureServiceBusQueue replyQueue(AzureServiceBusTransport transport) =>
        transport.Queues.Single(q => q.IsUsedForReplies);

    private static AzureServiceBusQueue retryQueue(AzureServiceBusTransport transport) =>
        transport.RetryQueue.ShouldNotBeNull();

    public class InlineReplies : IEndpointPolicy
    {
        public void Apply(Endpoint endpoint, IWolverineRuntime runtime)
        {
            if (endpoint is AzureServiceBusQueue { IsUsedForReplies: true } queue)
            {
                queue.Mode = EndpointMode.Inline;
                queue.MaximumConcurrentCalls = 32;
            }
        }
    }

    public class InlineRetries : IEndpointPolicy
    {
        public void Apply(Endpoint endpoint, IWolverineRuntime runtime)
        {
            if (endpoint is AzureServiceBusQueue queue &&
                queue.EndpointName == AzureServiceBusTransport.RetryEndpointName)
            {
                queue.Mode = EndpointMode.Inline;
            }
        }
    }
}
