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
/// GH-6063 (the Azure Service Bus twin of GH-6049). EnableDeadLetterQueueRecovery() used to register one
/// settings object, the first broker's transport and one listener for the whole application, so a named
/// broker that enabled recovery shared the first broker's settings and its dead letters were never drained,
/// while its endpoints still reported NativeWithRecovery. Each broker now has its own settings, and the one
/// hosted listener runs a recovery consumer per broker over that broker's own client.
/// </summary>
public class Bug_6063_dead_letter_recovery_per_broker_registration
{
    private static readonly BrokerName Other = new("other");

    private static WolverineOptions twoBrokers(Action<AzureServiceBusConfiguration> configureDefault,
        Action<AzureServiceBusConfiguration> configureNamed)
    {
        var options = new WolverineOptions();
        configureDefault(options.UseAzureServiceBus("Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b"));
        configureNamed(options.AddNamedAzureServiceBusBroker(Other,
            "Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b"));
        return options;
    }

    [Fact]
    public void two_brokers_register_one_hosted_listener()
    {
        var options = twoBrokers(x => x.EnableDeadLetterQueueRecovery(), x => x.EnableDeadLetterQueueRecovery());

        options.Services.Count(x => x.ServiceType == typeof(AzureServiceBusDeadLetterQueueRecoveryRegistration))
            .ShouldBe(1);
        options.Services.Count(x => x.ServiceType == typeof(IHostedService)).ShouldBe(1);

        // The transport is no longer registered in the container, the listener finds every broker itself
        options.Services.ShouldNotContain(x => x.ServiceType == typeof(AzureServiceBusTransport));
    }

    [Fact]
    public void each_broker_has_its_own_settings()
    {
        var options = twoBrokers(
            x => x.EnableDeadLetterQueueRecovery("orders"),
            x => x.EnableDeadLetterQueueRecovery("shipments"));

        var defaultBroker = options.AzureServiceBusTransport();
        var namedBroker = options.AzureServiceBusTransport(Other);

        defaultBroker.DeadLetterQueueRecovery.ShouldNotBeNull();
        namedBroker.DeadLetterQueueRecovery.ShouldNotBeNull();
        defaultBroker.DeadLetterQueueRecovery.ShouldNotBeSameAs(namedBroker.DeadLetterQueueRecovery);

        // The named broker's names do not leak into the default broker's settings, nor the other way around
        defaultBroker.DeadLetterQueueRecovery!.EndpointNames.ShouldBe(["orders"]);
        namedBroker.DeadLetterQueueRecovery!.EndpointNames.ShouldBe(["shipments"]);

        // Still in the container for anything that resolved it before: the first broker's settings
        options.Services
            .Where(x => x.ServiceType == typeof(AzureServiceBusDeadLetterQueueRecoverySettings))
            .Select(x => x.ImplementationInstance)
            .Single().ShouldBeSameAs(defaultBroker.DeadLetterQueueRecovery);
    }

    [Fact]
    public void a_broker_that_does_not_enable_recovery_has_no_settings()
    {
        var options = twoBrokers(_ => { }, x => x.EnableDeadLetterQueueRecovery());

        options.AzureServiceBusTransport().DeadLetterQueueRecovery.ShouldBeNull();
        options.AzureServiceBusTransport(Other).DeadLetterQueueRecovery.ShouldNotBeNull();
        options.Services.Count(x => x.ServiceType == typeof(IHostedService)).ShouldBe(1);
    }

    [Fact]
    public void configure_overload_configures_this_broker_only()
    {
        var options = twoBrokers(
            x => x.EnableDeadLetterQueueRecovery(),
            x => x.EnableDeadLetterQueueRecovery(settings => settings.EndpointNames.Add("incoming")));

        options.AzureServiceBusTransport().DeadLetterQueueRecovery!.EndpointNames.ShouldBeEmpty();
        options.AzureServiceBusTransport(Other).DeadLetterQueueRecovery!.EndpointNames.ShouldBe(["incoming"]);
    }

    [Fact]
    public void each_broker_reports_native_with_recovery_by_its_own_settings()
    {
        var options = twoBrokers(
            x => x.EnableDeadLetterQueueRecovery("orders"),
            x => x.EnableDeadLetterQueueRecovery("shipments"));

        AzureServiceBusQueue listening(AzureServiceBusTransport transport, string name)
        {
            var queue = transport.Queues[name];
            queue.IsListener = true;
            queue.Mode = EndpointMode.Inline;
            return queue;
        }

        var defaultBroker = options.AzureServiceBusTransport();
        var namedBroker = options.AzureServiceBusTransport(Other);

        listening(defaultBroker, "orders").DeadLetterStorage.ShouldBe(DeadLetterStorageMode.NativeWithRecovery);
        listening(defaultBroker, "shipments").DeadLetterStorage.ShouldBe(DeadLetterStorageMode.Native);
        listening(namedBroker, "shipments").DeadLetterStorage.ShouldBe(DeadLetterStorageMode.NativeWithRecovery);
        listening(namedBroker, "orders").DeadLetterStorage.ShouldBe(DeadLetterStorageMode.Native);
    }

    [Fact]
    public void each_consumer_drains_its_own_brokers_sources()
    {
        var options = twoBrokers(
            x => x.EnableDeadLetterQueueRecovery(),
            x => x.EnableDeadLetterQueueRecovery());

        var defaultBroker = options.AzureServiceBusTransport();
        var namedBroker = options.AzureServiceBusTransport(Other);

        var orders = defaultBroker.Queues["orders"];
        orders.IsListener = true;
        orders.Mode = EndpointMode.Inline;

        var shipments = namedBroker.Queues["shipments"];
        shipments.IsListener = true;
        shipments.Mode = EndpointMode.Inline;

        var defaultConsumer = new AzureServiceBusDeadLetterRecoveryConsumer(defaultBroker,
            defaultBroker.DeadLetterQueueRecovery!, null!, NullLogger.Instance);
        var namedConsumer = new AzureServiceBusDeadLetterRecoveryConsumer(namedBroker,
            namedBroker.DeadLetterQueueRecovery!, null!, NullLogger.Instance);

        // Each consumer drains its own broker's queues (plus that broker's managed dead letter queue), never the
        // other broker's
        defaultConsumer.SourceNames().ShouldContain("orders");
        defaultConsumer.SourceNames().ShouldNotContain("shipments");
        namedConsumer.SourceNames().ShouldContain("shipments");
        namedConsumer.SourceNames().ShouldNotContain("orders");
    }

    [Fact]
    public void the_hosted_listener_runs_a_consumer_per_broker_with_recovery()
    {
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseAzureServiceBus("Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b")
                    .EnableDeadLetterQueueRecovery();
                opts.AddNamedAzureServiceBusBroker(Other,
                        "Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b")
                    .EnableDeadLetterQueueRecovery();
                opts.AddNamedAzureServiceBusBroker(new BrokerName("none"),
                    "Endpoint=sb://localhost;SharedAccessKeyName=a;SharedAccessKey=b");
            }).Build();

        var listener = host.Services.GetServices<IHostedService>()
            .OfType<AzureServiceBusDeadLetterQueueListener>().Single();

        listener.Consumers.Select(x => x.Transport.Protocol).OrderBy(x => x)
            .ShouldBe(["asb", "other"]);
    }
}

/// <summary>
/// GH-6063 end to end, against both Azure Service Bus emulators in docker-compose.yml (asb-emulator and
/// asb-emulator-2). A default broker and a named broker each enable recovery and each dead-letter a message
/// natively. Both dead letters must reach wolverine_dead_letters, each with its own broker's scheme.
/// </summary>
public class Bug_6063_dead_letter_recovery_per_broker : IAsyncLifetime
{
    private static readonly BrokerName Second = new("asbsecond");
    private readonly string _defaultQueue = "gh6063a" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _namedQueue = "gh6063b" + Guid.NewGuid().ToString("N")[..8];
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        await AzureServiceBusTesting.DeleteAllEmulatorObjectsAsync(Servers.AzureServiceBusTenantManagementConnectionString);

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "Gh6063";
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6063_asb");

                opts.UseAzureServiceBusTesting()
                    .AutoProvision()
                    .AutoPurgeOnStartup()
                    .EnableDeadLetterQueueRecovery();

                opts.AddNamedAzureServiceBusBroker(Second, Servers.AzureServiceBusTenantConnectionString)
                    .AutoProvision()
                    .AutoPurgeOnStartup()
                    .EnableDeadLetterQueueRecovery();

                opts.AzureServiceBusTransport(Second).ManagementConnectionString =
                    Servers.AzureServiceBusTenantManagementConnectionString;

                // Inline, so each failure goes to its queue's native $DeadLetterQueue on its own broker
                opts.PublishMessage<Gh6063DefaultMessage>().ToAzureServiceBusQueue(_defaultQueue);
                opts.ListenToAzureServiceBusQueue(_defaultQueue).ProcessInline();

                opts.PublishMessage<Gh6063NamedMessage>().ToAzureServiceBusQueueOnNamedBroker(Second, _namedQueue);
                opts.ListenToAzureServiceBusQueueOnNamedBroker(Second, _namedQueue).ProcessInline();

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
    public async Task both_brokers_drain_their_dead_letters()
    {
        await _host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .PublishMessageAndWaitAsync(new Gh6063DefaultMessage());

        await _host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .PublishMessageAndWaitAsync(new Gh6063NamedMessage());

        var store = _host.Services.GetRequiredService<IMessageStore>();

        IReadOnlyList<DeadLetterEnvelope> envelopes = [];
        var deadline = DateTimeOffset.UtcNow.Add(60.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            var results = await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery { PageSize = 100 },
                CancellationToken.None);
            envelopes = results.Envelopes;
            if (envelopes.Count >= 2) break;
            await Task.Delay(500, TestContext.Current.CancellationToken);
        }

        envelopes.Select(x => x.Envelope.Destination?.ToString()).OrderBy(x => x).ShouldBe([
            $"asb://queue/{_defaultQueue}",
            $"asbsecond://queue/{_namedQueue}"
        ]);
    }
}

public record Gh6063DefaultMessage;

public record Gh6063NamedMessage;

public static class Gh6063MessageHandler
{
    public static void Handle(Gh6063DefaultMessage message) => throw new DivideByZeroException("default broker");

    public static void Handle(Gh6063NamedMessage message) => throw new DivideByZeroException("named broker");
}
