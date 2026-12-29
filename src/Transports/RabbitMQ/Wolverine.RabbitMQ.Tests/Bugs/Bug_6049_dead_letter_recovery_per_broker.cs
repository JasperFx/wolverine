using System.Net;
using System.Net.Http.Json;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using RabbitMQ.Client;
using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Bugs;

/// <summary>
/// GH-6049. EnableDeadLetterQueueRecovery() registered one listener for the whole application, bound to the
/// first broker that enabled it, and a named broker that also enabled it only added its dead letter queue to
/// that list. The named broker's dead letter queue was then consumed over the default broker's connection, which
/// is a 404 when the brokers are on different virtual hosts, and that failure stopped the recovery of both
/// brokers for the life of the process. Every broker now recovers its own dead letter queues over its own
/// connection, and a queue that fails to consume does not stop the others.
/// </summary>
public class Bug_6049_dead_letter_recovery_per_broker : IAsyncLifetime
{
    private const int MessagesPerBroker = 20;

    private readonly BrokerName theNamedBroker = new("gh6049");
    private readonly string _virtualHost = "gh6049_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _ordersQueue = "gh6049_orders_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _paymentsQueue = "gh6049_payments_" + Guid.NewGuid().ToString("N")[..8];
    private string OrdersDeadLetterQueue => _ordersQueue + "_DLQ";
    private string PaymentsDeadLetterQueue => _paymentsQueue + "_DLQ";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        await RabbitVirtualHosts.CreateAsync(_virtualHost);

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6049";
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6049_rabbit");

                // The default broker, on the default virtual host
                opts.UseRabbitMq()
                    .AutoProvision()
                    .AutoPurgeOnStartup()
                    .EnableDeadLetterQueueRecovery(OrdersDeadLetterQueue);

                // A named broker on a different virtual host, so its dead letter queue does not exist on the
                // default broker's connection
                opts.AddNamedRabbitMqBroker(theNamedBroker, f => f.VirtualHost = _virtualHost)
                    .AutoProvision()
                    .AutoPurgeOnStartup()
                    .EnableDeadLetterQueueRecovery(PaymentsDeadLetterQueue);

                opts.PublishMessage<Gh6049Order>().ToRabbitQueue(_ordersQueue);
                opts.ListenToRabbitQueue(_ordersQueue)
                    .DeadLetterQueueing(new DeadLetterQueue(OrdersDeadLetterQueue));

                opts.PublishMessage<Gh6049Payment>().ToRabbitQueueOnNamedBroker(theNamedBroker, _paymentsQueue);
                opts.ListenToRabbitQueueOnNamedBroker(theNamedBroker, _paymentsQueue)
                    .DeadLetterQueueing(new DeadLetterQueue(PaymentsDeadLetterQueue));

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
        await channel.QueueDeleteAsync(_ordersQueue);
        await channel.QueueDeleteAsync(OrdersDeadLetterQueue);

        await RabbitVirtualHosts.DeleteAsync(_virtualHost);
    }

    [Fact]
    public void each_broker_keeps_its_own_dead_letter_queues()
    {
        var transports = _host.GetRuntime().Options.Transports.OfType<RabbitMqTransport>().ToArray();

        var defaultBroker = transports.Single(x => x.Protocol == RabbitMqTransport.ProtocolName);
        defaultBroker.DeadLetterQueueRecovery.QueueNames.ShouldBe([OrdersDeadLetterQueue]);

        var namedBroker = transports.Single(x => x.Protocol == theNamedBroker.Name);
        namedBroker.DeadLetterQueueRecovery.QueueNames.ShouldBe([PaymentsDeadLetterQueue]);

        // One listener, with a consumer per broker
        var listener = _host.Services.GetServices<IHostedService>().OfType<DeadLetterQueueListener>().Single();
        listener.Consumers.Select(x => x.Transport).ShouldBe([defaultBroker, namedBroker], ignoreOrder: true);
    }

    [Fact]
    public async Task both_brokers_dead_letter_queues_drain_into_dead_letter_storage()
    {
        var bus = _host.MessageBus();
        for (var i = 0; i < MessagesPerBroker; i++)
        {
            await bus.PublishAsync(new Gh6049Order(i));
            await bus.PublishAsync(new Gh6049Payment(i));
        }

        var messageStore = _host.Services.GetRequiredService<IMessageStore>();
        var token = TestContext.Current.CancellationToken;

        var orders = 0;
        var payments = 0;
        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            var results = await messageStore.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery { PageSize = 1000 }, token);
            orders = results.Envelopes.Count(x => x.MessageType?.Contains(nameof(Gh6049Order)) == true);
            payments = results.Envelopes.Count(x => x.MessageType?.Contains(nameof(Gh6049Payment)) == true);

            if (orders >= MessagesPerBroker && payments >= MessagesPerBroker) break;

            await Task.Delay(500.Milliseconds(), token);
        }

        orders.ShouldBe(MessagesPerBroker, "the default broker's dead letters should all be recovered");
        payments.ShouldBe(MessagesPerBroker, "the named broker's dead letters should all be recovered");

        // And both native dead letter queues are drained, each on its own virtual host
        (await messageCountAsync("/", OrdersDeadLetterQueue)).ShouldBe(0u);
        (await messageCountAsync(_virtualHost, PaymentsDeadLetterQueue)).ShouldBe(0u);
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
/// GH-6049. A dead letter queue that cannot be consumed, such as one that does not exist, used to close the one
/// channel every dead letter queue shared and end the recovery for good. Each queue has its own channel now, and
/// the failing one is retried with a backoff while the others keep recovering.
/// </summary>
public class Bug_6049_a_failing_dead_letter_queue_does_not_stop_the_others : IAsyncLifetime
{
    private readonly string _queueName = "gh6049_iso_" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _missingQueue = "gh6049_missing_" + Guid.NewGuid().ToString("N")[..8];
    private string DeadLetterQueueName => _queueName + "_DLQ";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6049Isolation";
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6049_iso");

                // The missing queue is never declared, so consuming it is a 404 from Rabbit MQ
                opts.UseRabbitMq()
                    .AutoProvision()
                    .AutoPurgeOnStartup()
                    .EnableDeadLetterQueueRecovery(_missingQueue, DeadLetterQueueName);

                opts.PublishMessage<Gh6049Order>().ToRabbitQueue(_queueName);
                opts.ListenToRabbitQueue(_queueName)
                    .DeadLetterQueueing(new DeadLetterQueue(DeadLetterQueueName));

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
        await channel.QueueDeleteAsync(_missingQueue);
    }

    [Fact]
    public async Task the_good_queue_still_recovers_and_the_missing_one_is_picked_up_once_it_exists()
    {
        var token = TestContext.Current.CancellationToken;

        await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .PublishMessageAndWaitAsync(new Gh6049Order(1));

        var messageStore = _host.Services.GetRequiredService<IMessageStore>();
        (await waitForDeadLettersAsync(messageStore, 1, token)).ShouldBe(1);

        // The missing queue was retried rather than abandoned: once it exists, its consumer arrives
        await using var conn = await new ConnectionFactory { HostName = "localhost", Port = RabbitTesting.LanePort }.CreateConnectionAsync(token);
        await using var channel = await conn.CreateChannelAsync(cancellationToken: token);
        await channel.QueueDeclareAsync(_missingQueue, durable: true, exclusive: false, autoDelete: false,
            cancellationToken: token);

        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());
        uint consumers = 0;
        while (DateTimeOffset.UtcNow < deadline)
        {
            consumers = (await channel.QueueDeclarePassiveAsync(_missingQueue, token)).ConsumerCount;
            if (consumers > 0) break;
            await Task.Delay(250.Milliseconds(), token);
        }

        consumers.ShouldBe(1u);
    }

    private static async Task<int> waitForDeadLettersAsync(IMessageStore store, int expected, CancellationToken token)
    {
        var count = 0;
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            var results = await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery { PageSize = 100 }, token);
            count = results.Envelopes.Count();
            if (count >= expected) break;
            await Task.Delay(250.Milliseconds(), token);
        }

        return count;
    }
}

/// <summary>
/// GH-6049. Infrastructure-free coverage of what EnableDeadLetterQueueRecovery() registers for several brokers.
/// </summary>
public class Bug_6049_dead_letter_recovery_registration
{
    private readonly BrokerName theNamedBroker = new("gh6049reg");

    [Fact]
    public void each_broker_keeps_its_own_queue_names_and_one_listener_is_registered()
    {
        var options = new WolverineOptions();

        options.UseRabbitMq().EnableDeadLetterQueueRecovery("orders_DLQ");
        options.AddNamedRabbitMqBroker(theNamedBroker, f => f.VirtualHost = "other")
            .EnableDeadLetterQueueRecovery(x =>
            {
                x.QueueNames.Add("payments_DLQ");
                x.PrefetchCount = 50;
            });

        var transports = options.Transports.OfType<RabbitMqTransport>().ToArray();
        var defaultBroker = transports.Single(x => x.Protocol == RabbitMqTransport.ProtocolName);
        var namedBroker = transports.Single(x => x.Protocol == theNamedBroker.Name);

        defaultBroker.EnableDeadLetterQueueRecovery.ShouldBeTrue();
        defaultBroker.DeadLetterQueueRecovery.QueueNames.ShouldBe(["orders_DLQ"]);
        defaultBroker.DeadLetterQueueRecovery.PrefetchCount.ShouldBe((ushort)10);

        namedBroker.EnableDeadLetterQueueRecovery.ShouldBeTrue();
        namedBroker.DeadLetterQueueRecovery.QueueNames.ShouldBe(["payments_DLQ"]);
        namedBroker.DeadLetterQueueRecovery.PrefetchCount.ShouldBe((ushort)50);

        options.Services.Count(x => x.ServiceType == typeof(IHostedService)
                                    && (x.ImplementationType == typeof(DeadLetterQueueListener)
                                        || x.ImplementationFactory?.Method.ReturnType == typeof(DeadLetterQueueListener)))
            .ShouldBe(1);

        options.Services.Count(x => x.ServiceType == typeof(DeadLetterQueueRecoveryRegistration)).ShouldBe(1);

        // No broker is registered as THE Rabbit MQ transport any more
        options.Services.ShouldNotContain(x => x.ServiceType == typeof(RabbitMqTransport));

        // Kept for anything that resolves it: the settings of the first broker to enable recovery
        options.Services.Where(x => x.ServiceType == typeof(DeadLetterQueueRecoverySettings))
            .Select(x => x.ImplementationInstance).Single().ShouldBeSameAs(defaultBroker.DeadLetterQueueRecovery);
    }

    [Fact]
    public void the_queue_names_overload_does_not_duplicate_names()
    {
        var options = new WolverineOptions();

        options.UseRabbitMq()
            .EnableDeadLetterQueueRecovery("one", "two")
            .EnableDeadLetterQueueRecovery("two", "three")
            .EnableDeadLetterQueueRecovery();

        options.Transports.GetOrCreate<RabbitMqTransport>().DeadLetterQueueRecovery.QueueNames
            .ShouldBe(["one", "two", "three"]);
    }

    [Fact]
    public void with_no_queue_names_the_consumer_reads_the_brokers_own_dead_letter_queue()
    {
        var transport = new RabbitMqTransport();
        var consumer = new DeadLetterQueueRecoveryConsumer(transport, transport.DeadLetterQueueRecovery,
            NSubstitute.Substitute.For<Wolverine.Runtime.IWolverineRuntime>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);

        consumer.QueueNames.ShouldBe([transport.DeadLetterQueue.QueueName]);
    }
}

public record Gh6049Order(int Number);

public record Gh6049Payment(int Number);

public static class Gh6049Handler
{
    public static void Handle(Gh6049Order message) => throw new DivideByZeroException("GH-6049 order");

    public static void Handle(Gh6049Payment message) => throw new DivideByZeroException("GH-6049 payment");
}

internal static class RabbitVirtualHosts
{
    public static async Task CreateAsync(string virtualHost)
    {
        using var client = managementClient();

        var created = await client.PutAsync($"api/vhosts/{Uri.EscapeDataString(virtualHost)}", null);
        created.EnsureSuccessStatusCode();

        var granted = await client.PutAsJsonAsync(
            $"api/permissions/{Uri.EscapeDataString(virtualHost)}/guest",
            new { configure = ".*", write = ".*", read = ".*" });
        granted.EnsureSuccessStatusCode();
    }

    public static async Task DeleteAsync(string virtualHost)
    {
        using var client = managementClient();
        await client.DeleteAsync($"api/vhosts/{Uri.EscapeDataString(virtualHost)}");
    }

    private static HttpClient managementClient()
    {
        var handler = new HttpClientHandler { Credentials = new NetworkCredential("guest", "guest") };
        return new HttpClient(handler) { BaseAddress = new Uri("http://localhost:" + RabbitTesting.LaneManagementPort + "/") };
    }
}
