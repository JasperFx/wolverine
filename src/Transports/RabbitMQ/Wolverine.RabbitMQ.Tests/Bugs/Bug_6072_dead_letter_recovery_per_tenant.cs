using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using RabbitMQ.Client;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Bugs;

/// <summary>
/// GH-6072. A tenant aware queue listens in every tenant's virtual host (AddTenant()), so a message that fails for
/// a tenant is dead lettered natively in that tenant's virtual host. Dead letter queue recovery only read the
/// broker's own connection, so those dead letters never reached the dead letter storage. Every tenant now gets a
/// recovery consumer of its own, over its own connection, and the recovered dead letters carry the tenant id.
/// </summary>
public class Bug_6072_dead_letter_recovery_per_tenant : IAsyncLifetime
{
    private const int MessagesPerTenant = 5;

    private readonly string _virtualHostOne = "gh6072_one_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _virtualHostTwo = "gh6072_two_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _queueName = "gh6072_" + Guid.NewGuid().ToString("N")[..8];
    private string DeadLetterQueueName => _queueName + "_DLQ";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        await RabbitVirtualHosts.CreateAsync(_virtualHostOne);
        await RabbitVirtualHosts.CreateAsync(_virtualHostTwo);

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6072";
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6072_rabbit");

                opts.UseRabbitMq()
                    .AutoProvision()
                    .AutoPurgeOnStartup()
                    .AddTenant("one", _virtualHostOne)
                    .AddTenant("two", _virtualHostTwo)
                    .EnableDeadLetterQueueRecovery(DeadLetterQueueName);

                opts.PublishMessage<Gh6072Message>().ToRabbitQueue(_queueName);
                opts.ListenToRabbitQueue(_queueName)
                    .DeadLetterQueueing(new DeadLetterQueue(DeadLetterQueueName));

                opts.OnException<DivideByZeroException>().MoveToErrorQueue();

                opts.LocalRoutingConventionDisabled = true;
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null!)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();
        await channel.QueueDeleteAsync(_queueName);
        await channel.QueueDeleteAsync(DeadLetterQueueName);

        await RabbitVirtualHosts.DeleteAsync(_virtualHostOne);
        await RabbitVirtualHosts.DeleteAsync(_virtualHostTwo);
    }

    [Fact]
    public void the_broker_and_each_tenant_have_their_own_recovery_consumer()
    {
        var transport = _host.GetRuntime().Options.Transports.GetOrCreate<RabbitMqTransport>();
        var listener = _host.Services.GetServices<IHostedService>().OfType<DeadLetterQueueListener>().Single();

        listener.Consumers.Select(x => x.TenantId).ShouldBe([null, "one", "two"], ignoreOrder: true);
        listener.Consumers.ShouldAllBe(x => x.Transport == transport);

        foreach (var tenant in transport.Tenants)
        {
            var consumer = listener.Consumers.Single(x => x.TenantId == tenant.TenantId);
            consumer.ConnectionTransport.ShouldBeSameAs(tenant.Transport);
            consumer.QueueNames.ShouldBe([DeadLetterQueueName]);
        }
    }

    [Fact]
    public async Task each_tenants_dead_letters_are_recovered_with_the_tenant_id()
    {
        var bus = _host.MessageBus();
        for (var i = 0; i < MessagesPerTenant; i++)
        {
            await bus.PublishAsync(new Gh6072Message(i), new DeliveryOptions { TenantId = "one" });
            await bus.PublishAsync(new Gh6072Message(i), new DeliveryOptions { TenantId = "two" });
        }

        var messageStore = _host.Services.GetRequiredService<IMessageStore>();
        var token = TestContext.Current.CancellationToken;

        var one = 0;
        var two = 0;
        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            var results = await messageStore.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery { PageSize = 1000 }, token);
            var recovered = results.Envelopes.Where(x => x.MessageType?.Contains(nameof(Gh6072Message)) == true).ToArray();
            one = recovered.Count(x => x.Envelope.TenantId == "one");
            two = recovered.Count(x => x.Envelope.TenantId == "two");

            if (one >= MessagesPerTenant && two >= MessagesPerTenant) break;

            await Task.Delay(500.Milliseconds(), token);
        }

        one.ShouldBe(MessagesPerTenant, "tenant one's dead letters should all be recovered from its virtual host");
        two.ShouldBe(MessagesPerTenant, "tenant two's dead letters should all be recovered from its virtual host");

        // Both tenant dead letter queues are drained, each in the tenant's own virtual host
        (await messageCountAsync(_virtualHostOne, DeadLetterQueueName)).ShouldBe(0u);
        (await messageCountAsync(_virtualHostTwo, DeadLetterQueueName)).ShouldBe(0u);
    }

    private static async Task<uint> messageCountAsync(string virtualHost, string queueName)
    {
        // Acks land a moment after the database write
        var deadline = DateTimeOffset.UtcNow.Add(10.Seconds());
        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort, VirtualHost = virtualHost }
            .CreateConnectionAsync();
        await using var channel = await conn.CreateChannelAsync();

        while (true)
        {
            var count = (await channel.QueueDeclarePassiveAsync(queueName)).MessageCount;
            if (count == 0 || DateTimeOffset.UtcNow > deadline) return count;

            await Task.Delay(250.Milliseconds());
        }
    }
}

/// <summary>
/// GH-6072. Infrastructure-free coverage of which tenant recovery consumers a broker gets.
/// </summary>
public class Bug_6072_tenant_recovery_consumers
{
    private static RabbitMqTransport transportWithTenants()
    {
        var transport = new RabbitMqTransport();
        transport.Tenants["one"] = new RabbitMqTenant("one", "vh_one");
        transport.Tenants["two"] = new RabbitMqTenant("two", new RabbitMqTransport());
        return transport;
    }

    private static IEnumerable<DeadLetterQueueRecoveryConsumer> forTenants(RabbitMqTransport transport)
    {
        return DeadLetterQueueRecoveryConsumer.ForTenants(transport, transport.DeadLetterQueueRecovery,
            Substitute.For<IWolverineRuntime>(), NullLogger.Instance);
    }

    [Fact]
    public void one_consumer_per_tenant_over_the_tenants_own_connection()
    {
        var transport = transportWithTenants();
        transport.DeadLetterQueueRecovery.QueueNames.Add("orders_DLQ");

        var queue = transport.Queues["orders"];
        queue.IsListener = true;
        queue.DeadLetterQueue = new DeadLetterQueue("orders_DLQ");

        var consumers = forTenants(transport).ToArray();

        consumers.Select(x => x.TenantId).ShouldBe(["one", "two"], ignoreOrder: true);
        foreach (var tenant in transport.Tenants)
        {
            var consumer = consumers.Single(x => x.TenantId == tenant.TenantId);
            consumer.ConnectionTransport.ShouldBeSameAs(tenant.Transport);
            consumer.Transport.ShouldBeSameAs(transport);
            consumer.QueueNames.ShouldBe(["orders_DLQ"]);
        }
    }

    [Fact]
    public void the_brokers_own_dead_letter_queue_by_default()
    {
        var transport = transportWithTenants();

        // A tenant aware listener that dead letters into the broker's default dead letter queue
        transport.Queues["orders"].IsListener = true;

        forTenants(transport).Select(x => x.QueueNames).ShouldAllBe(x => x.SequenceEqual(new[] { transport.DeadLetterQueue.QueueName }));
    }

    [Fact]
    public void none_for_a_global_listener()
    {
        var transport = transportWithTenants();
        transport.DeadLetterQueueRecovery.QueueNames.Add("orders_DLQ");

        var queue = transport.Queues["orders"];
        queue.IsListener = true;
        queue.TenancyBehavior = TenancyBehavior.Global;
        queue.DeadLetterQueue = new DeadLetterQueue("orders_DLQ");

        forTenants(transport).ShouldBeEmpty();
    }

    [Fact]
    public void none_for_a_queue_that_only_sends()
    {
        var transport = transportWithTenants();
        transport.DeadLetterQueueRecovery.QueueNames.Add("orders_DLQ");

        transport.Queues["orders"].DeadLetterQueue = new DeadLetterQueue("orders_DLQ");

        forTenants(transport).ShouldBeEmpty();
    }

    [Fact]
    public void only_the_queues_a_tenant_aware_listener_dead_letters_into()
    {
        var transport = transportWithTenants();
        transport.DeadLetterQueueRecovery.QueueNames.AddRange(["orders_DLQ", "payments_DLQ"]);

        var orders = transport.Queues["orders"];
        orders.IsListener = true;
        orders.DeadLetterQueue = new DeadLetterQueue("orders_DLQ");

        var payments = transport.Queues["payments"];
        payments.IsListener = true;
        payments.TenancyBehavior = TenancyBehavior.Global;
        payments.DeadLetterQueue = new DeadLetterQueue("payments_DLQ");

        forTenants(transport).ShouldAllBe(x => x.QueueNames.SequenceEqual(new[] { "orders_DLQ" }));
    }

    [Fact]
    public void none_when_dead_lettering_uses_wolverine_storage()
    {
        var transport = transportWithTenants();
        transport.DeadLetterQueueRecovery.QueueNames.Add("orders_DLQ");

        var queue = transport.Queues["orders"];
        queue.IsListener = true;
        queue.DeadLetterQueue = new DeadLetterQueue("orders_DLQ", DeadLetterQueueMode.WolverineStorage);

        forTenants(transport).ShouldBeEmpty();
    }

    [Fact]
    public void none_without_tenants()
    {
        var transport = new RabbitMqTransport();
        transport.Queues["orders"].IsListener = true;

        forTenants(transport).ShouldBeEmpty();
    }

    [Fact]
    public void the_listener_runs_the_broker_and_every_tenant()
    {
        var options = new WolverineOptions();
        options.UseRabbitMq()
            .AddTenant("one", "vh_one")
            .AddTenant("two", "vh_two")
            .EnableDeadLetterQueueRecovery();

        var transport = options.Transports.GetOrCreate<RabbitMqTransport>();
        transport.Queues["orders"].IsListener = true;

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);

        var listener = new DeadLetterQueueListener(runtime, NullLogger<DeadLetterQueueListener>.Instance);

        listener.Consumers.Select(x => x.TenantId).ShouldBe([null, "one", "two"], ignoreOrder: true);
        listener.Consumers[0].TenantId.ShouldBeNull();
        listener.Consumers.ShouldAllBe(x => x.Transport == transport);
    }
}

public record Gh6072Message(int Number);

public static class Gh6072Handler
{
    public static void Handle(Gh6072Message message) => throw new DivideByZeroException("GH-6072");
}
