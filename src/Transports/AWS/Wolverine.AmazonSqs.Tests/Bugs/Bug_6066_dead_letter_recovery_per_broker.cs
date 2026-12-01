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
using Wolverine.Util;
using Xunit;

namespace Wolverine.AmazonSqs.Tests.Bugs;

/// <summary>
/// GH-6066. EnableDeadLetterQueueRecovery() on a named Amazon SQS broker never drained that broker's dead
/// letters: there was one app-wide settings object and one listener over the first broker's transport, so the
/// named broker's queues reported NativeWithRecovery that never ran, and the dead letter queue names it passed
/// were looked up on the first broker's account or region. Each broker now owns its settings, and one hosted
/// listener runs an independent consumer per broker over that broker's own client.
/// </summary>
public class Bug_6066_dead_letter_recovery_per_broker
{
    private static readonly BrokerName Payments = new("payments");

    private static WolverineOptions twoBrokers(out AmazonSqsTransport defaultBroker,
        out AmazonSqsTransport namedBroker)
    {
        var options = new WolverineOptions();

        options.UseAmazonSqsTransport().EnableDeadLetterQueueRecovery("orders-dlq");
        options.AddNamedAmazonSqsBroker(Payments).EnableDeadLetterQueueRecovery(x => x.QueueNames.Add("payments-dlq"));

        defaultBroker = options.Transports.GetOrCreate<AmazonSqsTransport>();
        namedBroker = options.Transports.GetOrCreate<AmazonSqsTransport>(Payments);

        return options;
    }

    private static SqsDeadLetterQueueListener listenerFor(WolverineOptions options)
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        return new SqsDeadLetterQueueListener(runtime, NullLogger<SqsDeadLetterQueueListener>.Instance);
    }

    [Fact]
    public void two_brokers_register_one_hosted_listener()
    {
        var options = twoBrokers(out _, out _);

        options.Services.Count(x => x.ServiceType == typeof(SqsDeadLetterQueueRecoveryRegistration)).ShouldBe(1);
        options.Services.Count(x => x.ServiceType == typeof(IHostedService) && x.ImplementationFactory != null)
            .ShouldBe(1);
    }

    [Fact]
    public void the_transport_is_no_longer_registered_in_the_container()
    {
        var options = twoBrokers(out _, out _);

        options.Services.ShouldNotContain(x => x.ServiceType == typeof(AmazonSqsTransport));
    }

    [Fact]
    public void each_broker_has_its_own_settings()
    {
        twoBrokers(out var defaultBroker, out var namedBroker);

        defaultBroker.DeadLetterQueueRecovery.ShouldNotBeNull();
        namedBroker.DeadLetterQueueRecovery.ShouldNotBeNull();
        namedBroker.DeadLetterQueueRecovery.ShouldNotBeSameAs(defaultBroker.DeadLetterQueueRecovery);

        defaultBroker.DeadLetterQueueRecovery.QueueNames.ShouldBe(["orders-dlq"]);
        namedBroker.DeadLetterQueueRecovery.QueueNames.ShouldBe(["payments-dlq"]);
    }

    [Fact]
    public void settings_stay_in_the_container_for_back_compat_as_the_first_brokers()
    {
        var options = twoBrokers(out var defaultBroker, out _);

        options.Services
            .Where(x => x.ServiceType == typeof(AmazonSqsDeadLetterQueueRecoverySettings))
            .Select(x => x.ImplementationInstance)
            .ShouldBe([defaultBroker.DeadLetterQueueRecovery]);
    }

    [Fact]
    public void the_listener_runs_one_consumer_per_broker_with_recovery()
    {
        var options = twoBrokers(out var defaultBroker, out var namedBroker);

        // A third broker that does not enable recovery gets no consumer
        options.AddNamedAmazonSqsBroker(new BrokerName("quiet"));

        var consumers = listenerFor(options).Consumers;

        consumers.Select(x => x.Transport).ShouldBe([defaultBroker, namedBroker], ignoreOrder: true);
    }

    [Fact]
    public void a_named_brokers_queue_names_do_not_leak_into_the_default_broker()
    {
        var options = twoBrokers(out var defaultBroker, out var namedBroker);

        var consumers = listenerFor(options).Consumers;

        consumers.Single(x => x.Transport == defaultBroker).ResolveQueueNames().ShouldBe(["orders-dlq"]);
        consumers.Single(x => x.Transport == namedBroker).ResolveQueueNames().ShouldBe(["payments-dlq"]);

        // And resolving them never creates a queue on the other broker
        defaultBroker.Queues.Contains("payments-dlq").ShouldBeFalse();
    }

    [Fact]
    public void configure_overload_queue_names_are_sanitized_like_the_params_overload()
    {
        var options = new WolverineOptions();
        options.UseAmazonSqsTransport().EnableDeadLetterQueueRecovery(x => x.QueueNames.Add("acme.payments.dlq"));

        listenerFor(options).Consumers.Single().ResolveQueueNames().ShouldBe(["acme-payments-dlq"]);
    }

    [Fact]
    public void only_the_broker_enabling_recovery_reports_native_with_recovery()
    {
        var options = new WolverineOptions();
        options.UseAmazonSqsTransport();
        options.AddNamedAmazonSqsBroker(Payments).EnableDeadLetterQueueRecovery();

        var defaultBroker = options.Transports.GetOrCreate<AmazonSqsTransport>();
        var namedBroker = options.Transports.GetOrCreate<AmazonSqsTransport>(Payments);

        var orders = defaultBroker.Queues["orders"];
        orders.IsListener = true;
        var payments = namedBroker.Queues["payments"];
        payments.IsListener = true;

        orders.DeadLetterStorage.ShouldBe(DeadLetterStorageMode.Native);
        payments.DeadLetterStorage.ShouldBe(DeadLetterStorageMode.NativeWithRecovery);

        listenerFor(options).Consumers.Single().Transport.ShouldBeSameAs(namedBroker);
    }
}

/// <summary>
/// GH-6066 end to end: a default broker and a named broker on the same LocalStack, the named broker signing for a
/// different region so its queues live apart from the default broker's. Both enable recovery, the named broker
/// with an explicit dead letter queue name that does not exist on the default broker, and both drain.
/// </summary>
public class Bug_6066_dead_letter_recovery_per_broker_end_to_end : IAsyncLifetime
{
    private static readonly BrokerName Payments = new("payments6066");

    private readonly string _ordersQueue = $"orders-6066-{Guid.NewGuid():N}";
    private readonly string _paymentsQueue = $"payments-6066-{Guid.NewGuid():N}";
    private readonly string _paymentsDeadLetterQueue = $"payments-6066-dlq-{Guid.NewGuid():N}";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "SqsDlqRecoveryPerBroker";
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.UseAmazonSqsTransportLocally()
                    .AutoProvision()
                    .EnableDeadLetterQueueRecovery();

                // Same LocalStack, another region, so this broker's queues are not the default broker's
                opts.UseAmazonSqsTransportLocallyAsNamedBroker(Payments)
                    .AutoProvision()
                    .EnableDeadLetterQueueRecovery(x => x.QueueNames.Add(_paymentsDeadLetterQueue));
                opts.Transports.GetOrCreate<AmazonSqsTransport>(Payments).Config.AuthenticationRegion = "eu-west-1";

                opts.Services.AddMarten(m =>
                {
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "sqs_dlq_recovery_6066";
                    m.DisableNpgsqlLogging = true;
                }).IntegrateWithWolverine();

                opts.ListenToSqsQueue(_ordersQueue);
                opts.ListenToSqsQueueOnNamedBroker(Payments, _paymentsQueue)
                    .ConfigureDeadLetterQueue(_paymentsDeadLetterQueue);

                opts.PublishMessage<Gh6066OrderFailed>().ToSqsQueue(_ordersQueue);
                opts.PublishMessage<Gh6066PaymentFailed>().ToSqsQueueOnNamedBroker(Payments, _paymentsQueue);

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
    public async Task both_brokers_drain_their_own_dead_letter_queues()
    {
        var bus = _host.MessageBus();
        await bus.PublishAsync(new Gh6066OrderFailed("order"));
        await bus.PublishAsync(new Gh6066PaymentFailed("payment"));

        var messageStore = _host.Services.GetRequiredService<IMessageStore>();
        var query = new DeadLetterEnvelopeQuery { PageSize = 100 };

        IReadOnlyList<DeadLetterEnvelope> recovered = [];
        var deadline = DateTimeOffset.UtcNow.Add(45.Seconds());

        while (DateTimeOffset.UtcNow < deadline)
        {
            var results = await messageStore.DeadLetters.QueryAsync(query, CancellationToken.None);
            recovered = results.Envelopes;
            if (recovered.Any(x => x.MessageType == typeof(Gh6066OrderFailed).ToMessageTypeName()) &&
                recovered.Any(x => x.MessageType == typeof(Gh6066PaymentFailed).ToMessageTypeName()))
            {
                break;
            }

            await Task.Delay(500, TestContext.Current.CancellationToken);
        }

        var order = recovered.SingleOrDefault(x => x.MessageType == typeof(Gh6066OrderFailed).ToMessageTypeName());
        var payment = recovered.SingleOrDefault(x => x.MessageType == typeof(Gh6066PaymentFailed).ToMessageTypeName());

        order.ShouldNotBeNull("The default broker's dead letter was not recovered");
        payment.ShouldNotBeNull("The named broker's dead letter was not recovered");

        // Each recovered dead letter carries its own broker's scheme
        payment.Envelope.Destination!.Scheme.ShouldBe(Payments.Name);
        order.Envelope.Destination!.Scheme.ShouldBe("sqs");
    }
}

public record Gh6066OrderFailed(string Value);

public record Gh6066PaymentFailed(string Value);

public static class Gh6066FailingHandler
{
    public static void Handle(Gh6066OrderFailed message) =>
        throw new DivideByZeroException($"GH-6066 order failure: {message.Value}");

    public static void Handle(Gh6066PaymentFailed message) =>
        throw new DivideByZeroException($"GH-6066 payment failure: {message.Value}");
}
