using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.ComplianceTests;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace Wolverine.AmazonSqs.Tests;

/// <summary>
/// GH-6445. <c>SqsHealthCheck.GetBrokerQueueDepthAsync</c> only recognized the default <c>sqs</c> scheme, so an
/// endpoint on a named broker always got null, and it read the queue name from the URI's path although an SQS
/// endpoint is <c>{protocol}://{queueName}</c>, so it answered null for the default broker too.
/// </summary>
public class broker_queue_depth_6445
{
    private readonly BrokerName theBrokerName = new("depth6445");

    private static string nextQueueName() => "depth6445-" + Guid.NewGuid().ToString("N")[..12];

    private static async Task<IHost> publisherAsync(Action<WolverineOptions> configure)
    {
        return await WolverineHost.ForAsync(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery();
            configure(opts);
            opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
        });
    }

    private static async Task sendAsync(IHost host, int count)
    {
        var bus = host.MessageBus();
        for (var i = 0; i < count; i++)
        {
            await bus.SendAsync(new SqsDepthMessage(i));
        }
    }

    // Nothing listens to the queue, so whatever is sent stays there
    private static async Task<long?> waitForDepthAsync(WolverineTransportHealthCheck healthCheck, Uri uri, long expected)
    {
        long? depth = null;
        var deadline = DateTimeOffset.UtcNow.Add(15.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            depth = await healthCheck.GetBrokerQueueDepthAsync(uri, TestContext.Current.CancellationToken);
            if (depth == expected) return depth;
            await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        }

        return depth;
    }

    [Fact]
    public async Task reports_the_depth_of_a_queue_on_the_default_broker()
    {
        var queueName = nextQueueName();
        using var host = await publisherAsync(opts =>
        {
            opts.UseAmazonSqsTransportLocally().AutoProvision().AutoPurgeOnStartup();
            opts.PublishMessage<SqsDepthMessage>().ToSqsQueue(queueName).SendInline();
        });

        await sendAsync(host, 3);

        var transport = host.GetRuntime().Options.Transports.GetOrCreate<AmazonSqsTransport>();
        var healthCheck = transport.BuildHealthCheck(host.GetRuntime());

        healthCheck.Protocol.ShouldBe("sqs");
        (await waitForDepthAsync(healthCheck, new Uri($"sqs://{queueName}"), 3)).ShouldBe(3);
    }

    [Fact]
    public async Task reports_the_depth_of_a_queue_on_a_named_broker()
    {
        var queueName = nextQueueName();
        using var host = await publisherAsync(opts =>
        {
            opts.UseAmazonSqsTransportLocallyAsNamedBroker(theBrokerName).AutoProvision().AutoPurgeOnStartup();
            opts.PublishMessage<SqsDepthMessage>().ToSqsQueueOnNamedBroker(theBrokerName, queueName).SendInline();
        });

        await sendAsync(host, 3);

        var transport = (AmazonSqsTransport)host.GetRuntime().Options.Transports.ForScheme(theBrokerName.Name)!;
        var healthCheck = transport.BuildHealthCheck(host.GetRuntime());

        healthCheck.Protocol.ShouldBe(theBrokerName.Name);
        (await waitForDepthAsync(healthCheck, new Uri($"{theBrokerName.Name}://{queueName}"), 3)).ShouldBe(3);
    }
}

public record SqsDepthMessage(int Number);
