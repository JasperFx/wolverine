using Amazon.Runtime;
using Amazon.SQS;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using Wolverine.AmazonSqs.Internal;
using Wolverine.Configuration;
using Wolverine.Marten;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Runtime;
using Wolverine.Transports.Sending;
using Wolverine.Util;
using Xunit;

namespace Wolverine.AmazonSqs.Tests.Bugs;

/// <summary>
/// GH-6073. Amazon SQS dead letter queue recovery drained only the broker's own account or region. A tenant added
/// with <c>AddTenant()</c> listens to its tenant-aware queues on its own account or region, so its redrive dead
/// letter queues are there too, and recovery never read them. Recovery now drains the dead letter queue of every
/// tenant-aware queue on every tenant's own client as well, and the recovered dead letters carry the tenant id.
/// </summary>
public class Bug_6073_dead_letter_recovery_per_tenant
{
    private static WolverineOptions tenantedBroker(out AmazonSqsTransport transport,
        Action<AmazonSqsDeadLetterQueueRecoverySettings>? configure = null)
    {
        var options = new WolverineOptions();

        options.UseAmazonSqsTransport()
            .EnableDeadLetterQueueRecovery(configure ?? (_ => { }))
            .AddTenant("red", c => c.AuthenticationRegion = "us-west-2")
            .AddTenant("blue", c => c.AuthenticationRegion = "eu-west-1");

        transport = options.Transports.GetOrCreate<AmazonSqsTransport>();

        return options;
    }

    private static SqsDeadLetterQueueRecoveryConsumer consumerFor(WolverineOptions options)
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        return new SqsDeadLetterQueueListener(runtime, NullLogger<SqsDeadLetterQueueListener>.Instance)
            .Consumers.Single();
    }

    private static AmazonSqsQueue listenTo(AmazonSqsTransport transport, string queueName)
    {
        var queue = transport.Queues[queueName];
        queue.IsListener = true;
        return queue;
    }

    [Fact]
    public void a_tenant_aware_queue_is_drained_on_every_tenants_own_transport()
    {
        var options = tenantedBroker(out var transport);
        listenTo(transport, "orders").DeadLetterQueueName = "orders-dlq";

        var sources = consumerFor(options).ResolveTenantSources();

        sources.Select(x => (x.TenantId, x.QueueName)).ShouldBe([("red", "orders-dlq"), ("blue", "orders-dlq")],
            ignoreOrder: true);

        // Each over that tenant's own child transport, so its own client and queue cache
        sources.Single(x => x.TenantId == "red").Owner.ShouldBeSameAs(transport.Tenants["red"].Transport);
        sources.Single(x => x.TenantId == "blue").Owner.ShouldBeSameAs(transport.Tenants["blue"].Transport);
    }

    [Fact]
    public void the_broker_still_drains_its_own_dead_letter_queue()
    {
        var options = tenantedBroker(out var transport);
        listenTo(transport, "orders").DeadLetterQueueName = "orders-dlq";

        var sources = consumerFor(options).ResolveSources();

        sources.Count.ShouldBe(3);
        var own = sources.Single(x => x.TenantId == null);
        own.Owner.ShouldBeSameAs(transport);
        own.QueueName.ShouldBe("orders-dlq");
    }

    [Fact]
    public void a_queue_that_is_not_tenant_aware_stays_on_the_broker()
    {
        var options = tenantedBroker(out var transport);
        var orders = listenTo(transport, "orders");
        orders.DeadLetterQueueName = "orders-dlq";
        orders.TenancyBehavior = TenancyBehavior.Global;

        var consumer = consumerFor(options);

        consumer.ResolveTenantSources().ShouldBeEmpty();
        consumer.ResolveQueueNames().ShouldBe(["orders-dlq"]);
    }

    [Fact]
    public void an_unset_dead_letter_queue_name_uses_the_transport_default_on_the_tenants()
    {
        var options = tenantedBroker(out var transport);
        listenTo(transport, "orders");

        consumerFor(options).ResolveTenantSources().Select(x => x.QueueName).Distinct()
            .ShouldBe([AmazonSqsTransport.DeadLetterQueueName]);
    }

    [Fact]
    public void queues_sharing_a_dead_letter_queue_drain_it_once_per_tenant()
    {
        var options = tenantedBroker(out var transport);
        listenTo(transport, "orders").DeadLetterQueueName = "shared-dlq";
        listenTo(transport, "invoices").DeadLetterQueueName = "shared-dlq";

        consumerFor(options).ResolveTenantSources().Count.ShouldBe(2);
    }

    [Fact]
    public void explicit_recovery_queue_names_limit_what_is_drained_on_the_tenants()
    {
        var options = tenantedBroker(out var transport, x => x.QueueNames.Add("orders-dlq"));
        listenTo(transport, "orders").DeadLetterQueueName = "orders-dlq";
        listenTo(transport, "invoices").DeadLetterQueueName = "invoices-dlq";

        consumerFor(options).ResolveTenantSources().Select(x => x.QueueName).Distinct()
            .ShouldBe(["orders-dlq"]);
    }

    [Fact]
    public void a_queue_with_dead_lettering_disabled_has_nothing_to_drain_on_the_tenants()
    {
        var options = tenantedBroker(out var transport);
        listenTo(transport, "orders").DeadLetterQueueName = null;

        consumerFor(options).ResolveTenantSources().ShouldBeEmpty();
    }

    [Fact]
    public void a_broker_without_tenants_has_no_tenant_sources()
    {
        var options = new WolverineOptions();
        options.UseAmazonSqsTransport().EnableDeadLetterQueueRecovery();
        listenTo(options.Transports.GetOrCreate<AmazonSqsTransport>(), "orders");

        consumerFor(options).ResolveTenantSources().ShouldBeEmpty();
    }

    [Fact]
    public void resolving_tenant_sources_never_creates_queues()
    {
        var options = tenantedBroker(out var transport);
        listenTo(transport, "orders").DeadLetterQueueName = "orders-dlq";

        consumerFor(options).ResolveSources();

        transport.Tenants["red"].Transport.Queues.Contains("orders-dlq").ShouldBeFalse();
        transport.Tenants["red"].Transport.Queues.Contains("orders").ShouldBeFalse();
    }
}

/// <summary>
/// GH-6073 end to end: a broker with two tenants, each in its own region of the same LocalStack (which keeps every
/// region's queues apart). A message fails for each tenant, its tenant listener moves it to the dead letter queue
/// on that tenant's own region, and recovery moves both into wolverine_dead_letters, each with its tenant id. And a
/// message that lands in a tenant's dead letter queue without any tenant id (a native redrive, another producer)
/// is recovered with the tenant id of the region it was found in.
/// </summary>
public class Bug_6073_dead_letter_recovery_per_tenant_end_to_end : IAsyncLifetime
{
    private static readonly string ServiceUrl = LocalStackLane.Url;

    private readonly string _queue = $"tenants-6073-{Guid.NewGuid():N}";
    private readonly string _deadLetterQueue = $"tenants-6073-dlq-{Guid.NewGuid():N}";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "SqsDlqRecoveryPerTenant";
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.UseAmazonSqsTransport(c =>
                    {
                        c.ServiceURL = ServiceUrl;
                        c.AuthenticationRegion = "us-east-1";
                    })
                    .Credentials(new BasicAWSCredentials("ignore", "ignore"))
                    .AutoProvision()
                    .TenantIdBehavior(TenantedIdBehavior.FallbackToDefault)
                    .EnableDeadLetterQueueRecovery()
                    .AddTenant("red6073", c =>
                    {
                        c.ServiceURL = ServiceUrl;
                        c.AuthenticationRegion = "us-west-2";
                    })
                    .AddTenant("blue6073", c =>
                    {
                        c.ServiceURL = ServiceUrl;
                        c.AuthenticationRegion = "eu-west-1";
                    });

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "sqs_dlq_recovery_6073";
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine();

                // Inline, so a failure is dead lettered by the listener that received it: a tenant's own listener
                // moves it to the dead letter queue on that tenant's own region
                opts.ListenToSqsQueue(_queue).ConfigureDeadLetterQueue(_deadLetterQueue).ProcessInline();
                opts.PublishMessage<Gh6073TenantFailed>().ToSqsQueue(_queue);

                opts.Policies.DisableConventionalLocalRouting();
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync();

        await _host.ResetResourceState();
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
    public async Task each_tenants_dead_letters_are_recovered_with_its_tenant_id()
    {
        var bus = _host.MessageBus();
        await bus.PublishAsync(new Gh6073TenantFailed("red"), new DeliveryOptions { TenantId = "red6073" });
        await bus.PublishAsync(new Gh6073TenantFailed("blue"), new DeliveryOptions { TenantId = "blue6073" });

        var messageStore = _host.Services.GetRequiredService<IMessageStore>();
        var query = new DeadLetterEnvelopeQuery { PageSize = 100 };
        var messageType = typeof(Gh6073TenantFailed).ToMessageTypeName();

        IReadOnlyList<DeadLetterEnvelope> recovered = [];
        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());

        while (DateTimeOffset.UtcNow < deadline)
        {
            var results = await messageStore.DeadLetters.QueryAsync(query, CancellationToken.None);
            recovered = results.Envelopes.Where(x => x.MessageType == messageType).ToList();
            if (recovered.Count >= 2) break;

            await Task.Delay(500, TestContext.Current.CancellationToken);
        }

        recovered.Select(x => x.Envelope.TenantId).ShouldBe(["red6073", "blue6073"], ignoreOrder: true,
            "Both tenants' dead letters should be recovered from their own regions");

        // Recovered from the dead letter queue under the broker's own scheme, not the tenants' child transports'
        recovered.ShouldAllBe(x => x.Envelope.Destination!.Scheme == "sqs");
    }

    [Fact]
    public async Task a_message_in_a_tenants_dead_letter_queue_is_recovered_as_that_tenants()
    {
        var red = $"red-{Guid.NewGuid():N}";
        var blue = $"blue-{Guid.NewGuid():N}";

        // Nothing on these says which tenant they belong to, only the region they sit in
        await sendRawAsync("us-west-2", red);
        await sendRawAsync("eu-west-1", blue);

        var messageStore = _host.Services.GetRequiredService<IMessageStore>();
        var query = new DeadLetterEnvelopeQuery { PageSize = 100 };

        IDictionary<string, DeadLetterEnvelope> recovered = new Dictionary<string, DeadLetterEnvelope>();
        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());

        while (DateTimeOffset.UtcNow < deadline)
        {
            var results = await messageStore.DeadLetters.QueryAsync(query, CancellationToken.None);
            recovered = results.Envelopes
                .Where(x => x.Envelope.Data != null)
                .Select(x => (Body: System.Text.Encoding.UTF8.GetString(x.Envelope.Data!), DeadLetter: x))
                .Where(x => x.Body.Contains(red) || x.Body.Contains(blue))
                .ToDictionary(x => x.Body.Contains(red) ? red : blue, x => x.DeadLetter);

            if (recovered.Count == 2) break;

            await Task.Delay(500, TestContext.Current.CancellationToken);
        }

        recovered.ShouldContainKey(red, "The dead letter in the red tenant's region was not recovered");
        recovered.ShouldContainKey(blue, "The dead letter in the blue tenant's region was not recovered");

        recovered[red].Envelope.TenantId.ShouldBe("red6073");
        recovered[blue].Envelope.TenantId.ShouldBe("blue6073");
    }

    private async Task sendRawAsync(string region, string body)
    {
        using var client = new AmazonSQSClient(new BasicAWSCredentials("ignore", "ignore"),
            new AmazonSQSConfig { ServiceURL = ServiceUrl, AuthenticationRegion = region });

        var queueUrl = (await client.GetQueueUrlAsync(_deadLetterQueue, TestContext.Current.CancellationToken))
            .QueueUrl;
        await client.SendMessageAsync(queueUrl, $"{{\"value\":\"{body}\"}}", TestContext.Current.CancellationToken);
    }
}

public record Gh6073TenantFailed(string Tenant);

public static class Gh6073FailingHandler
{
    public static void Handle(Gh6073TenantFailed message) =>
        throw new DivideByZeroException($"GH-6073 tenant failure: {message.Tenant}");
}
