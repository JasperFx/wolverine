using Amazon.Runtime;
using Amazon.SQS;
using Amazon.SQS.Model;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports.Sending;
using Xunit;

namespace Wolverine.AmazonSqs.Tests.Bugs;

/// <summary>
/// GH-6080. A buffered (or durable) receiver builds one dead letter sender for the whole endpoint, and on a
/// tenant-aware SQS queue that sender used the broker's own client, so a message that failed on a tenant's own
/// account or region was dead lettered into the broker's dead letter queue instead of the tenant's. The dead letter
/// sender now routes by tenant id to the tenant's own dead letter queue, over the tenant's own client.
/// </summary>
public class Bug_6080_buffered_tenant_dead_letters
{
    private static AmazonSqsTransport tenantedBroker()
    {
        var options = new WolverineOptions();

        options.UseAmazonSqsTransport()
            .AddTenant("red", c => c.AuthenticationRegion = "us-west-2")
            .AddTenant("blue", c => c.AuthenticationRegion = "eu-west-1");

        return options.Transports.GetOrCreate<AmazonSqsTransport>();
    }

    private static IWolverineRuntime runtime()
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.LoggerFactory.Returns(NullLoggerFactory.Instance);
        return runtime;
    }

    private static AmazonSqsQueue deadLetterQueueOf(ISender sender)
    {
        return sender.ShouldBeOfType<InlineSqsSender>().Queue;
    }

    [Fact]
    public void a_tenant_aware_queue_dead_letters_into_each_tenants_own_dead_letter_queue()
    {
        var transport = tenantedBroker();
        var orders = transport.Queues["orders"];
        orders.DeadLetterQueueName = "orders-dlq";

        orders.TryBuildDeadLetterSender(runtime(), out var sender).ShouldBeTrue();

        var tenanted = sender.ShouldBeOfType<TenantedSender>();
        var tenantSenders = tenanted.TenantSenders().ToDictionary(x => x.Key, x => x.Value);
        tenantSenders.Keys.ShouldBe(["red", "blue"], ignoreOrder: true);

        // The tenant's own twin of the dead letter queue, on the tenant's own transport and so its own client
        deadLetterQueueOf(tenantSenders["red"])
            .ShouldBeSameAs(transport.Tenants["red"].Transport.Queues["orders-dlq"]);
        deadLetterQueueOf(tenantSenders["blue"])
            .ShouldBeSameAs(transport.Tenants["blue"].Transport.Queues["orders-dlq"]);
    }

    [Fact]
    public void a_message_without_a_known_tenant_dead_letters_into_the_brokers_own_queue()
    {
        var transport = tenantedBroker();
        var orders = transport.Queues["orders"];
        orders.DeadLetterQueueName = "orders-dlq";

        orders.TryBuildDeadLetterSender(runtime(), out var sender).ShouldBeTrue();

        var tenanted = sender.ShouldBeOfType<TenantedSender>();
        deadLetterQueueOf(tenanted.DefaultSender).ShouldBeSameAs(transport.Queues["orders-dlq"]);

        // Never refused or dropped, whatever the transport's TenantedIdBehavior says about sending: no tenant id and
        // unknown tenant ids fall back to the broker's dead letter queue
        tenanted.TenantedIdBehavior.ShouldBe(TenantedIdBehavior.FallbackToDefault);
    }

    [Fact]
    public void an_unset_dead_letter_queue_name_uses_the_default_on_the_tenants()
    {
        var transport = tenantedBroker();
        var orders = transport.Queues["orders"];

        orders.TryBuildDeadLetterSender(runtime(), out var sender).ShouldBeTrue();

        var tenanted = sender.ShouldBeOfType<TenantedSender>();
        tenanted.TenantSenders().Select(x => deadLetterQueueOf(x.Value).QueueName).Distinct()
            .ShouldBe([AmazonSqsTransport.DeadLetterQueueName]);
    }

    [Fact]
    public void a_queue_that_is_not_tenant_aware_dead_letters_into_the_brokers_queue()
    {
        var transport = tenantedBroker();
        var orders = transport.Queues["orders"];
        orders.DeadLetterQueueName = "orders-dlq";
        orders.TenancyBehavior = TenancyBehavior.Global;

        orders.TryBuildDeadLetterSender(runtime(), out var sender).ShouldBeTrue();

        deadLetterQueueOf(sender!).ShouldBeSameAs(transport.Queues["orders-dlq"]);
    }

    [Fact]
    public void a_broker_without_tenants_dead_letters_into_its_own_queue()
    {
        var options = new WolverineOptions();
        options.UseAmazonSqsTransport();
        var transport = options.Transports.GetOrCreate<AmazonSqsTransport>();
        var orders = transport.Queues["orders"];
        orders.DeadLetterQueueName = "orders-dlq";

        orders.TryBuildDeadLetterSender(runtime(), out var sender).ShouldBeTrue();

        deadLetterQueueOf(sender!).ShouldBeSameAs(transport.Queues["orders-dlq"]);
    }

    [Fact]
    public void a_queue_with_dead_lettering_disabled_still_has_no_dead_letter_sender()
    {
        var transport = tenantedBroker();
        var orders = transport.Queues["orders"];
        orders.DeadLetterQueueName = null;

        orders.TryBuildDeadLetterSender(runtime(), out var sender).ShouldBeFalse();
        sender.ShouldBeNull();
    }
}

/// <summary>
/// GH-6080 end to end: a broker with two tenants, each in its own region of the same LocalStack (which keeps every
/// region's queues apart), listening with the default buffered listener. A message that fails for a tenant lands in
/// the dead letter queue in that tenant's own region, and one without a tenant in the broker's.
/// </summary>
public class Bug_6080_buffered_tenant_dead_letters_end_to_end : IAsyncLifetime
{
    private static readonly string ServiceUrl = LocalStackLane.Url;

    private readonly string _queue = $"tenants-6080-{Guid.NewGuid():N}";
    private readonly string _deadLetterQueue = $"tenants-6080-dlq-{Guid.NewGuid():N}";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "SqsBufferedTenantDeadLetters";

                opts.UseAmazonSqsTransport(c =>
                    {
                        c.ServiceURL = ServiceUrl;
                        c.AuthenticationRegion = "us-east-1";
                    })
                    .Credentials(new BasicAWSCredentials("ignore", "ignore"))
                    .AutoProvision()
                    .AddTenant("red6080", c =>
                    {
                        c.ServiceURL = ServiceUrl;
                        c.AuthenticationRegion = "us-west-2";
                    })
                    .AddTenant("blue6080", c =>
                    {
                        c.ServiceURL = ServiceUrl;
                        c.AuthenticationRegion = "eu-west-1";
                    });

                // The default buffered listener: dead letters go through the receiver's one dead letter sender
                opts.ListenToSqsQueue(_queue).ConfigureDeadLetterQueue(_deadLetterQueue);
                opts.PublishMessage<Gh6080TenantFailed>().ToSqsQueue(_queue);

                opts.OnException<DivideByZeroException>().MoveToErrorQueue();

                opts.Policies.DisableConventionalLocalRouting();
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task each_failure_is_dead_lettered_into_its_own_tenants_region()
    {
        var red = $"red-{Guid.NewGuid():N}";
        var blue = $"blue-{Guid.NewGuid():N}";
        var none = $"none-{Guid.NewGuid():N}";

        var bus = _host.MessageBus();
        await bus.PublishAsync(new Gh6080TenantFailed(red), new DeliveryOptions { TenantId = "red6080" });
        await bus.PublishAsync(new Gh6080TenantFailed(blue), new DeliveryOptions { TenantId = "blue6080" });
        await bus.PublishAsync(new Gh6080TenantFailed(none));

        var inRed = await readDeadLettersAsync("us-west-2", 1);
        var inBlue = await readDeadLettersAsync("eu-west-1", 1);
        var inBroker = await readDeadLettersAsync("us-east-1", 1);

        inRed.Select(x => x.Marker).ShouldBe([red], "The red tenant's failure belongs in the red tenant's region");
        inRed.Single().TenantId.ShouldBe("red6080");

        inBlue.Select(x => x.Marker).ShouldBe([blue], "The blue tenant's failure belongs in the blue tenant's region");
        inBlue.Single().TenantId.ShouldBe("blue6080");

        inBroker.Select(x => x.Marker).ShouldBe([none],
            "Only the failure without a tenant belongs in the broker's own region");
    }

    private async Task<List<(string Marker, string? TenantId)>> readDeadLettersAsync(string region, int expected)
    {
        using var client = new AmazonSQSClient(new BasicAWSCredentials("ignore", "ignore"),
            new AmazonSQSConfig { ServiceURL = ServiceUrl, AuthenticationRegion = region });

        var queueUrl = (await client.GetQueueUrlAsync(_deadLetterQueue, TestContext.Current.CancellationToken))
            .QueueUrl;

        var found = new List<(string Marker, string? TenantId)>();
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());

        // Keep reading a little past the expected count so a misrouted extra message would show up too
        var settleUntil = DateTimeOffset.MaxValue;
        while (DateTimeOffset.UtcNow < deadline && DateTimeOffset.UtcNow < settleUntil)
        {
            var response = await client.ReceiveMessageAsync(new ReceiveMessageRequest(queueUrl)
            {
                MaxNumberOfMessages = 10,
                WaitTimeSeconds = 1
            }, TestContext.Current.CancellationToken);

            foreach (var message in response.Messages ?? [])
            {
                var envelope = EnvelopeSerializer.Deserialize(Convert.FromBase64String(message.Body));
                var body = System.Text.Encoding.UTF8.GetString(envelope.Data ?? []);
                var marker = body.Split('"').FirstOrDefault(x =>
                    x.StartsWith("red-") || x.StartsWith("blue-") || x.StartsWith("none-"));

                if (marker != null) found.Add((marker, envelope.TenantId));
            }

            if (found.Count >= expected && settleUntil == DateTimeOffset.MaxValue)
            {
                settleUntil = DateTimeOffset.UtcNow.Add(2.Seconds());
            }
        }

        return found;
    }
}

public record Gh6080TenantFailed(string Marker);

public static class Gh6080FailingHandler
{
    public static void Handle(Gh6080TenantFailed message) =>
        throw new DivideByZeroException($"GH-6080 tenant failure: {message.Marker}");
}
