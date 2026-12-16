using System.Collections.Concurrent;
using Bobcat.Engine;
using IntegrationTests;
using JasperFx.Core;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.ErrorHandling;
using Wolverine.Kafka;
using Wolverine.Marten;
using Wolverine.Tracking;
using Wolverine.Transports.Tcp;
using Wolverine.Util;

namespace Wolverine.Bobcat.Tests.Delivery;

// GH-6688. Found in the Wolverine 7.2 rehearsal: a spec of a sending-failure rule could prove its retries only by the
// time that had passed and its outbox only by raw SQL, and a contract test of a raw JSON listener re-created the Kafka
// mapper by hand. ThenSendAttempts counts the sends to a stubbed endpoint, ThenOutboxIsEmpty and
// ThenNoOutgoingEnvelopesFor read the outbox through the message store's admin API, and WhenReceivedRaw takes a raw
// payload through the stubbed listener's own mapper to its handler.

public record PublishCart(Guid CartId);

public record CartPublished(Guid CartId);

public record RecordPublicationFailure(Guid CartId);

public record NotifyWarehouse(Guid CartId);

public record WarehouseNotified(Guid CartId);

// What the inventory system, which is not Wolverine, puts on the wire
public record ExternalInventoryChanged(Guid ProductId, int Inventory);

public record InventoryRecorded(Guid ProductId, int Inventory);

public class PublicationFailures
{
    public ConcurrentBag<Guid> Carts { get; } = new();
}

public static class DeliveryHandlers
{
    public static CartPublished Handle(PublishCart command) => new(command.CartId);

    public static WarehouseNotified Handle(NotifyWarehouse command) => new(command.CartId);

    public static void Handle(RecordPublicationFailure message, PublicationFailures failures) => failures.Carts.Add(message.CartId);

    public static void Handle(ExternalInventoryChanged message, IDocumentSession session)
        => session.Events.StartStream(message.ProductId, new InventoryRecorded(message.ProductId, message.Inventory));
}

public static class OrderSystemDelivery
{
    // Three retries, then the failure is recorded and the envelope leaves the outbox
    public static void WhenDeliveryFails(SendingFailurePolicies sending)
        => sending.OnException<Exception>()
            .RetryWithCooldown(50.Milliseconds(), 50.Milliseconds(), 50.Milliseconds())
            .Then.CustomAction(async (_, lifecycle, _) =>
            {
                if (lifecycle.Envelope?.Message is CartPublished cart)
                {
                    await lifecycle.PublishAsync(new RecordPublicationFailure(cart.CartId));
                }

                await lifecycle.CompleteAsync();
            }, "Record the cart's failed publication");
}

public sealed class DeliveryHost : IAsyncLifetime
{
    public static readonly Uri PublishedCarts = new("kafka://topic/published-carts");
    public static readonly Uri Warehouse = new("kafka://topic/warehouse");
    public static readonly Uri Inventories = new("kafka://topic/inventories");

    public IHost Host { get; private set; } = null!;
    public PublicationFailures Failures { get; } = new();

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "bobcat_delivery";
                        m.DisableNpgsqlLogging = true;
                    })
                    .IntegrateWithWolverine();

                opts.Policies.AutoApplyTransactions();
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.UseKafka("localhost:9092");

                // The order system: through the durable outbox, which is this application's choice for this endpoint
                opts.PublishMessage<CartPublished>()
                    .ToKafkaTopic("published-carts")
                    .PublishRawJson()
                    .UseDurableOutbox()
                    .ConfigureSending(OrderSystemDelivery.WhenDeliveryFails);

                opts.PublishMessage<WarehouseNotified>().ToKafkaTopic("warehouse");

                // The inventory system sends plain JSON
                opts.ListenToKafkaTopic("inventories").ReceiveRawJson<ExternalInventoryChanged>();

                opts.StubAllExternalTransports();

                opts.Services.AddSingleton(Failures);
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(DeliveryHandlers));
            })
            .StartAsync();

        await Host.CleanAllMartenDataAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }
}

[CollectionDefinition(nameof(DeliveryCollection))]
public class DeliveryCollection : ICollectionFixture<DeliveryHost>;

[Collection(nameof(DeliveryCollection))]
public class send_attempts_and_the_outbox_6688 : WolverineSpec, IAsyncLifetime
{
    private readonly DeliveryHost _app;

    public send_attempts_and_the_outbox_6688(DeliveryHost app) : base(app.Host)
    {
        _app = app;
        // The stubbed brokers never deliver back, so an act must not wait for them
        IncludeExternalTransports = false;
    }

    public async ValueTask InitializeAsync() => await ResetAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync()
    {
        _app.Host.RestoreAllSends();
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task a_send_the_broker_refuses_is_retried_by_the_rule_and_then_leaves_the_outbox()
    {
        var cart = Guid.NewGuid();
        _app.Host.SimulateSendFailures(DeliveryHost.PublishedCarts);

        await WhenReceived(new PublishCart(cart));

        // The first send and the rule's three retries
        await ThenSendAttempts(DeliveryHost.PublishedCarts, 4);
        await ThenNoOutgoingEnvelopesFor(DeliveryHost.PublishedCarts);
        await ThenOutboxIsEmpty();

        // The rule's last action ran
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        while (!_app.Failures.Carts.Contains(cart) && stopwatch.Elapsed < 5.Seconds())
        {
            await Task.Delay(25, TestContext.Current.CancellationToken);
        }

        _app.Failures.Carts.ShouldContain(cart);
    }

    [Fact]
    public async Task the_wrong_count_fails_naming_every_attempt()
    {
        _app.Host.SimulateSendFailures(DeliveryHost.PublishedCarts);

        await WhenReceived(new PublishCart(Guid.NewGuid()));

        var failure = await Should.ThrowAsync<SpecificationFailedException>(() =>
            ThenSendAttempts(DeliveryHost.PublishedCarts, 3));

        failure.Message.ShouldContain("Expected sending to kafka://topic/published-carts to be attempted 3 times, but it was attempted 4 times");
        failure.Message.ShouldContain("+0 ms failed (SimulatedSendFailureException)");
        failure.Message.ShouldContain("See the Send attempts report");
    }

    [Fact]
    public async Task a_healthy_send_is_attempted_once()
    {
        await WhenReceived(new NotifyWarehouse(Guid.NewGuid()));

        await ThenSendAttempts("kafka://topic/warehouse", 1);

        // Another act's sends are not this act's
        await WhenReceived(new NotifyWarehouse(Guid.NewGuid()));
        await ThenSendAttempts(DeliveryHost.Warehouse, 1);
        await ThenSendAttempts(DeliveryHost.PublishedCarts, 0);
    }

    [Fact]
    public async Task too_few_attempts_fails_and_names_where_the_sends_went()
    {
        EventuallyTimeout = 500.Milliseconds();

        await WhenReceived(new NotifyWarehouse(Guid.NewGuid()));

        var failure = await Should.ThrowAsync<SpecificationFailedException>(() =>
            ThenSendAttempts(DeliveryHost.PublishedCarts, 1));

        failure.Message.ShouldContain("Expected sending to kafka://topic/published-carts to be attempted once, but it was attempted 0 times.");
        failure.Message.ShouldContain("Sends were attempted to kafka://topic/warehouse");
    }

    [Fact]
    public async Task send_attempts_before_any_act_fails()
    {
        var failure = await Should.ThrowAsync<SpecificationFailedException>(() =>
            ThenSendAttempts(DeliveryHost.PublishedCarts, 1));

        failure.Message.ShouldContain("but no act has run");
    }

    [Fact]
    public async Task an_envelope_left_in_the_outbox_fails_the_outbox_steps()
    {
        EventuallyTimeout = 1.Seconds();

        // A broker that never answers: the envelope stays in the outbox
        _app.Host.SimulateHungSends(DeliveryHost.PublishedCarts);

        await WhenReceived(new PublishCart(Guid.NewGuid()));

        var forTheTopic = await Should.ThrowAsync<SpecificationFailedException>(() =>
            ThenNoOutgoingEnvelopesFor(DeliveryHost.PublishedCarts));
        forTheTopic.Message.ShouldContain("Expected nothing in the outbox for kafka://topic/published-carts, but 1 envelope (");
        forTheTopic.Message.ShouldContain("to kafka://topic/published-carts");
        forTheTopic.Message.ShouldContain("still waits there");

        var whole = await Should.ThrowAsync<SpecificationFailedException>(() => ThenOutboxIsEmpty());
        whole.Message.ShouldContain("Expected the outbox to be empty, but 1 envelope");

        // Nothing waits for another destination
        await ThenNoOutgoingEnvelopesFor(DeliveryHost.Warehouse);

        // Once the broker answers, the hung send is accepted and the envelope leaves the outbox
        _app.Host.RestoreSends(DeliveryHost.PublishedCarts);
        EventuallyTimeout = 10.Seconds();
        await ThenOutboxIsEmpty();
    }
}

[Collection(nameof(DeliveryCollection))]
public class receiving_raw_messages_6688 : WolverineSpec, IAsyncLifetime
{
    public receiving_raw_messages_6688(DeliveryHost app) : base(app.Host)
    {
        IncludeExternalTransports = false;
    }

    public async ValueTask InitializeAsync() => await ResetAsync(TestContext.Current.CancellationToken);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public async Task a_raw_payload_goes_through_the_listeners_mapper_to_its_handler()
    {
        var product = Guid.NewGuid();

        await WhenReceivedRaw(DeliveryHost.Inventories, $$"""
            {
              "productId": "{{product}}",
              "inventory": 5
            }
            """);

        ThenHandled<ExternalInventoryChanged>();
        ThenEvents(new InventoryRecorded(product, 5));
        LastAct.OwnMessages.Single().ShouldBe(new ExternalInventoryChanged(product, 5));
    }

    [Fact]
    public async Task a_payload_the_listener_cannot_read_is_the_act_failing()
    {
        await WhenReceivedRaw("kafka://topic/inventories", "{ this is not json");

        LastAct.Error.ShouldNotBeNull();
        LastAct.Error.ShouldBeAssignableTo<System.Text.Json.JsonException>();

        // A refusal step judges it
        ThenRefusedWith<System.Text.Json.JsonException>();

        var failure = Should.Throw<SpecificationFailedException>(() => ThenEvents(new InventoryRecorded(Guid.NewGuid(), 1)));
        failure.Message.ShouldContain("JsonException");
    }

    [Fact]
    public async Task an_endpoint_that_does_not_listen_is_a_mistake_in_the_specification()
    {
        var failure = await Should.ThrowAsync<SpecCriticalException>(() =>
            WhenReceivedRaw(DeliveryHost.Warehouse, "{}"));

        failure.Message.ShouldContain("does not listen");
    }

    [Fact]
    public async Task an_unknown_endpoint_is_a_mistake_in_the_specification()
    {
        var failure = await Should.ThrowAsync<SpecCriticalException>(() =>
            WhenReceivedRaw("kafka://topic/nowhere", "{}"));

        failure.Message.ShouldContain("has no endpoint at kafka://topic/nowhere");
    }
}

// Neither step has anything to read on a host with real brokers and no message store
public class delivery_steps_need_stubs_and_a_store_6688 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.PublishAllMessages().ToPort(PortFinder.GetAvailablePort());
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task send_attempts_need_stubbed_transports()
    {
        var scenario = new WolverineScenario(_host);
        await scenario.WhenTracked("nothing happens", () => Task.CompletedTask);

        var failure = await Should.ThrowAsync<SpecificationFailedException>(() =>
            scenario.ThenSendAttempts(TcpEndpoint.ToUri(2604), 1));

        failure.Message.ShouldContain("only a stubbed external endpoint records its send attempts");
    }

    [Fact]
    public async Task the_outbox_steps_need_a_message_store()
    {
        var scenario = new WolverineScenario(_host);

        var failure = await Should.ThrowAsync<SpecificationFailedException>(() => scenario.ThenOutboxIsEmpty());
        failure.Message.ShouldContain("has no message store, so it keeps no durable outbox");
    }
}
