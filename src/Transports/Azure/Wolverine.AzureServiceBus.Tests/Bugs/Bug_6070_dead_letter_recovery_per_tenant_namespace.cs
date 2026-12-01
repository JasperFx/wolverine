using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.AzureServiceBus.Internal;
using Wolverine.Configuration;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.AzureServiceBus.Tests.Bugs;

/// <summary>
/// GH-6070. A tenant added with AddTenantByConnectionString() has its own namespace, and tenant aware queues and
/// subscriptions listen there over the tenant's own transport, so a message that fails for that tenant is dead
/// lettered in the tenant's namespace. Dead letter queue recovery used to drain only the broker's own namespace.
/// The broker's recovery consumer now also drains each tenant's tenant aware sources over the tenant's client.
/// </summary>
public class Bug_6070_dead_letter_recovery_per_tenant_namespace_sources
{
    private static (AzureServiceBusTransport transport, AzureServiceBusDeadLetterRecoveryConsumer consumer) twoTenants(
        Action<AzureServiceBusTransport> configure)
    {
        var options = new WolverineOptions();
        options.UseAzureServiceBus("Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b")
            .AddTenantByConnectionString("one", "Endpoint=sb://one;SharedAccessKeyName=a;SharedAccessKey=b")
            .AddTenantByConnectionString("two", "Endpoint=sb://two;SharedAccessKeyName=a;SharedAccessKey=b")
            .EnableDeadLetterQueueRecovery();

        var transport = options.AzureServiceBusTransport();
        configure(transport);

        var consumer = new AzureServiceBusDeadLetterRecoveryConsumer(transport, transport.DeadLetterQueueRecovery!,
            null!, NullLogger.Instance);

        return (transport, consumer);
    }

    private static AzureServiceBusQueue listening(AzureServiceBusTransport transport, string name, EndpointMode mode)
    {
        var queue = transport.Queues[name];
        queue.IsListener = true;
        queue.Mode = mode;
        return queue;
    }

    [Fact]
    public void a_tenant_aware_queue_is_drained_in_every_tenant_namespace_over_the_tenants_transport()
    {
        var (transport, consumer) = twoTenants(t => listening(t, "orders", EndpointMode.Inline));

        var orders = consumer.Sources().Where(x => x.Name == "orders").ToArray();

        orders.Select(x => x.TenantId).ShouldBe([null, "one", "two"], ignoreOrder: true);
        orders.ShouldAllBe(x => x.IsSubQueue);

        orders.Single(x => x.TenantId == null).Transport.ShouldBeSameAs(transport);
        orders.Single(x => x.TenantId == "one").Transport.ShouldBeSameAs(transport.Tenants["one"].Transport);
        orders.Single(x => x.TenantId == "two").Transport.ShouldBeSameAs(transport.Tenants["two"].Transport);

        // The tenant sources still resolve the broker's own endpoint, for the mapper and the recovered Destination
        orders.ShouldAllBe(x => x.Endpoint == transport.Queues["orders"]);

        // SourceNames() stays the broker's own namespace
        consumer.SourceNames().Count(x => x == "orders").ShouldBe(1);
    }

    [Fact]
    public void a_global_queue_is_drained_only_in_the_brokers_own_namespace()
    {
        var (transport, consumer) = twoTenants(t =>
        {
            listening(t, "orders", EndpointMode.Inline).TenancyBehavior = TenancyBehavior.Global;
        });

        var orders = consumer.Sources().Where(x => x.Name == "orders").ToArray();
        orders.Length.ShouldBe(1);
        orders[0].TenantId.ShouldBeNull();
        orders[0].Transport.ShouldBeSameAs(transport);
    }

    [Fact]
    public void the_tenant_aware_managed_dead_letter_queue_is_drained_in_every_tenant_namespace()
    {
        var (transport, consumer) = twoTenants(t => listening(t, "orders", EndpointMode.BufferedInMemory));

        var managed = consumer.Sources().Where(x => x.Name == transport.DefaultDeadLetterQueueName).ToArray();

        managed.Select(x => x.TenantId).ShouldBe([null, "one", "two"], ignoreOrder: true);
        managed.ShouldAllBe(x => !x.IsSubQueue);
        managed.Single(x => x.TenantId == "two").Transport.ShouldBeSameAs(transport.Tenants["two"].Transport);
    }

    [Fact]
    public void a_global_managed_dead_letter_queue_is_drained_only_in_the_brokers_own_namespace()
    {
        var (transport, consumer) = twoTenants(t =>
        {
            listening(t, "orders", EndpointMode.BufferedInMemory);
            t.Queues[t.DefaultDeadLetterQueueName].TenancyBehavior = TenancyBehavior.Global;
        });

        consumer.Sources().Where(x => x.Name == transport.DefaultDeadLetterQueueName)
            .Select(x => x.TenantId).ShouldBe([null]);

        // The queue itself is tenant aware, so its native sub-queue is still drained per tenant
        consumer.Sources().Count(x => x.Name == "orders").ShouldBe(3);
    }

    [Fact]
    public void tenant_aware_and_global_subscriptions()
    {
        var (transport, consumer) = twoTenants(t =>
        {
            var tenanted = t.Topics["incoming"].FindOrCreateSubscription("tenanted");
            tenanted.IsListener = true;

            var global = t.Topics["incoming"].FindOrCreateSubscription("global");
            global.IsListener = true;
            global.TenancyBehavior = TenancyBehavior.Global;
        });

        consumer.Sources().Where(x => x.Name == "tenanted").Select(x => x.TenantId)
            .ShouldBe([null, "one", "two"], ignoreOrder: true);
        consumer.Sources().Single(x => x.Name == "tenanted" && x.TenantId == "one").Transport
            .ShouldBeSameAs(transport.Tenants["one"].Transport);

        consumer.Sources().Where(x => x.Name == "global").Select(x => x.TenantId).ShouldBe([null]);
    }

    [Fact]
    public void the_endpoint_name_filter_applies_to_the_tenant_sources_too()
    {
        var options = new WolverineOptions();
        options.UseAzureServiceBus("Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b")
            .AddTenantByConnectionString("one", "Endpoint=sb://one;SharedAccessKeyName=a;SharedAccessKey=b")
            .EnableDeadLetterQueueRecovery("orders");

        var transport = options.AzureServiceBusTransport();
        listening(transport, "orders", EndpointMode.Inline);
        listening(transport, "shipments", EndpointMode.Inline);

        var consumer = new AzureServiceBusDeadLetterRecoveryConsumer(transport, transport.DeadLetterQueueRecovery!,
            null!, NullLogger.Instance);

        consumer.Sources().Select(x => (x.Name, x.TenantId))
            .ShouldBe([("orders", null), ("orders", "one")], ignoreOrder: true);
    }
}

/// <summary>
/// GH-6070 end to end, against both Azure Service Bus emulators in docker-compose.yml: asb-emulator is the broker's
/// own namespace and asb-emulator-2 the namespace of tenant "tenantB". Messages fail for tenantB on an inline queue
/// (native $DeadLetterQueue in the tenant's namespace) and on a buffered queue (the managed dead letter queue in the
/// tenant's namespace), and one fails with no tenant. All three must reach wolverine_dead_letters, the tenant's two
/// carrying its tenant id.
/// </summary>
// Isolated, like strict_tenancy_5196: it uses asb-emulator-2 as a tenant namespace
[Trait("Isolated", "true")]
public class Bug_6070_dead_letter_recovery_per_tenant_namespace : IAsyncLifetime
{
    private const string Tenant = "tenantB";
    private readonly string _inlineQueue = "gh6070i" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _bufferedQueue = "gh6070b" + Guid.NewGuid().ToString("N")[..8];
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        await AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync(Servers.AzureServiceBusTenantManagementConnectionString);

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6070";
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6070_asb");

                opts.UseAzureServiceBusTesting()
                    .AutoProvision()
                    .AutoPurgeOnStartup()
                    .AddTenantByConnectionString(Tenant, Servers.AzureServiceBusTenantConnectionString)
                    .EnableDeadLetterQueueRecovery();

                // The tenant's emulator takes administration on its own management port
                opts.AzureServiceBusTransport().Tenants[Tenant].Transport.ManagementConnectionString =
                    Servers.AzureServiceBusTenantManagementConnectionString;

                // Inline: a failure goes to the queue's native $DeadLetterQueue in the namespace it was read from
                opts.PublishMessage<Gh6070InlineMessage>().ToAzureServiceBusQueue(_inlineQueue).SendInline();
                opts.ListenToAzureServiceBusQueue(_inlineQueue).ProcessInline();

                // Buffered: a failure goes to the managed dead letter queue in the namespace it was read from
                opts.PublishMessage<Gh6070BufferedMessage>().ToAzureServiceBusQueue(_bufferedQueue).SendInline();
                opts.ListenToAzureServiceBusQueue(_bufferedQueue).BufferedInMemory();

                opts.Policies.DisableConventionalLocalRouting();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null!)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync(Servers.AzureServiceBusTenantManagementConnectionString);
    }

    [Fact]
    public async Task dead_letters_in_the_tenant_namespace_are_recovered_with_the_tenant_id()
    {
        await _host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new Gh6070InlineMessage("tenant"), new DeliveryOptions { TenantId = Tenant });

        await _host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new Gh6070BufferedMessage("tenant"), new DeliveryOptions { TenantId = Tenant });

        await _host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new Gh6070InlineMessage("default"));

        var store = _host.Services.GetRequiredService<IMessageStore>();

        IReadOnlyList<DeadLetterEnvelope> envelopes = [];
        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            var results = await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery { PageSize = 100 },
                CancellationToken.None);
            envelopes = results.Envelopes;
            if (envelopes.Count >= 3) break;
            await Task.Delay(500, TestContext.Current.CancellationToken);
        }

        // The inline queue's native dead letters keep the queue as their destination
        envelopes.Where(x => x.Envelope.MessageType!.Contains(nameof(Gh6070InlineMessage)))
            .Select(x => (x.Envelope.Destination?.ToString(), x.Envelope.TenantId))
            .OrderBy(x => x.TenantId)
            .ShouldBe([
                ($"asb://queue/{_inlineQueue}", null),
                ($"asb://queue/{_inlineQueue}", Tenant)
            ]);

        // The buffered queue's failure was read back from the managed dead letter queue in the tenant's namespace
        envelopes.Where(x => x.Envelope.MessageType!.Contains(nameof(Gh6070BufferedMessage)))
            .Select(x => x.Envelope.TenantId)
            .ShouldBe([Tenant]);
    }
}

public record Gh6070InlineMessage(string Where);

public record Gh6070BufferedMessage(string Where);

public static class Gh6070MessageHandler
{
    public static void Handle(Gh6070InlineMessage message) => throw new DivideByZeroException(message.Where);

    public static void Handle(Gh6070BufferedMessage message) => throw new DivideByZeroException(message.Where);
}
