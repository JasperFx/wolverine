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
/// GH-6638. Against a real (LocalStack) broker, the health check probes the queue the application listens to with
/// GetQueueAttributes rather than listing the account's queues. LocalStack does not enforce IAM, so this proves the
/// probe works end to end; the unit tests in <c>Internal/sqs_health_check_probe_6638</c> prove ListQueues is not
/// called and that a failed probe is Unhealthy.
/// </summary>
public class sqs_health_check_probe_against_localstack_6638
{
    private static string nextQueueName(string role) => $"health6638-{role}-" + Guid.NewGuid().ToString("N")[..12];

    [Fact]
    public async Task probes_the_listened_queue_and_reports_healthy()
    {
        var listenedQueue = nextQueueName("in");
        var sentQueue = nextQueueName("out");

        using var host = await WolverineHost.ForAsync(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery();
            opts.UseAmazonSqsTransportLocally().AutoProvision();

            // Registered before the listener, so only the listener preference makes the probe pick the other one
            opts.PublishMessage<SqsHealthProbeMessage>().ToSqsQueue(sentQueue);
            opts.ListenToSqsQueue(listenedQueue);

            opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
        });

        var transport = host.GetRuntime().Options.Transports.GetOrCreate<AmazonSqsTransport>();
        var healthCheck = transport.BuildHealthCheck(host.GetRuntime())!;

        var result = await healthCheck.CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Healthy, result.Message);
        result.Data!["Probe"].ShouldBe("GetQueueAttributes");
        result.Data!["ProbeQueue"].ShouldBe(listenedQueue);
        result.Data!["ProbeQueueArn"].ShouldBeOfType<string>().ShouldEndWith(":" + listenedQueue);
        result.Data!.ContainsKey("QueueCount").ShouldBeFalse();
    }
}

public record SqsHealthProbeMessage(int Number);
