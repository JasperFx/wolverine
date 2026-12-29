using Azure.Messaging.EventHubs;
using Azure.Messaging.EventHubs.Primitives;
using Azure.Messaging.EventHubs.Processor;
using Azure.Storage.Blobs;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.AzureEventHubs.Internal;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace Wolverine.AzureEventHubs.Tests;

public class operating_on_the_emulator : IAsyncLifetime
{
    private readonly BlobContainerClient theCheckpoints = Checkpoints.NewContainer();

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;
    public async ValueTask DisposeAsync() => await theCheckpoints.DeleteIfExistsAsync();

    private static async Task<IHost> startAsync(Action<WolverineOptions> configure)
    {
        return await Host.CreateDefaultBuilder().UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.BrokerInitializationTimeout = TimeSpan.Zero;
            opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(NumberedHandler));
            configure(opts);
        }).StartAsync(TestContext.Current.CancellationToken);
    }

    private static Task<TransportHealthResult> healthOf(IHost host, BrokerName? name = null)
    {
        var runtime = host.GetRuntime();
        return runtime.Options.AzureEventHubsTransport(name).BuildHealthCheck(runtime)
            .CheckHealthAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task auto_provision_refuses_to_start_without_the_hub()
    {
        var ex = await Should.ThrowAsync<BrokerInitializationException>(() => startAsync(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).AutoProvision();
            opts.PublishMessage<Numbered>().ToAzureEventHub("no-such-hub");
        }));

        // Wherever the emulator runs: Testcontainers reports its host, which need not be localhost
        var host = EventHubsConnectionStringProperties.Parse(Servers.AzureEventHubsConnectionString).Endpoint.Host;
        ex.InnerException.ShouldBeOfType<InvalidOperationException>().Message
            .ShouldStartWith($"Event hub 'no-such-hub' does not exist in {host}, and Wolverine cannot create it.");
    }

    [Fact]
    public async Task a_missing_checkpoint_container_is_named_when_the_listener_cannot_start()
    {
        var ex = await Should.ThrowAsync<Exception>(() => startAsync(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).CheckpointToBlobStorage(theCheckpoints);
            opts.ListenToAzureEventHub("hub9");
        }));

        ex.ToString().ShouldContain("Could not start listening to event hub 'hub9'");
        ex.ToString().ShouldContain("checkpoint container");
    }

    [Fact]
    public async Task the_resource_check_covers_listeners_and_senders()
    {
        using var host = await startAsync(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).CheckpointToBlobStorage(theCheckpoints);
            opts.ListenToAzureEventHub("hub1");
            opts.ListenToAzureEventHub("hub2").ConsumerGroup("no-such-group");
            opts.PublishMessage<Numbered>().ToAzureEventHub("no-such-hub");
            opts.StubAllExternalTransports();
        });

        var runtime = host.GetRuntime();
        runtime.Options.AzureEventHubsTransport().TryBuildStatefulResource(runtime, out var resource).ShouldBeTrue();

        var ex = await Should.ThrowAsync<Exception>(() => resource!.Check(TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("eventhubs://hub/no-such-hub");
        ex.Message.ShouldContain("eventhubs://hub/hub2");
        ex.Message.ShouldNotContain("eventhubs://hub/hub1");
    }

    [Fact]
    public async Task checking_does_not_disturb_the_consumer_that_is_reading()
    {
        using var host = await startAsync(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).CheckpointToBlobStorage(theCheckpoints).AutoProvision();
            opts.ListenToAzureEventHub("hub9");
        });

        var hub = host.GetRuntime().Options.AzureEventHubsTransport().Hubs["hub9"];
        var listener = hub.Parent.Listeners.Single();
        await waitUntilAsync(() => listener.OwnedPartitions.Contains("0"));
        var progress = listener.Checkpointer.ProgressFor("0");

        for (var i = 0; i < 3; i++) (await hub.CheckAsync()).ShouldBeTrue();

        (await SpecAssert.ContinuallyAsync(() => ReferenceEquals(listener.Checkpointer.ProgressFor("0"), progress), 1.Seconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("listener.Checkpointer.ProgressFor(\"0\") stays the same progress for 1.Seconds()");
        listener.Problems.Current.ShouldBeEmpty();
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task health_follows_the_checkpoint_store_and_the_partitions()
    {
        await theCheckpoints.CreateAsync(cancellationToken: TestContext.Current.CancellationToken);
        var store = new BreakableStore(theCheckpoints);

        using var host = await startAsync(opts =>
        {
            opts.UseAzureEventHubs(Servers.AzureEventHubsConnectionString).CheckpointTo(store).ConfigureProcessor(x =>
            {
                x.LoadBalancingUpdateInterval = 200.Milliseconds();
                x.MaximumWaitTime = 500.Milliseconds();
            });
            opts.ListenToAzureEventHub("hub9");
        });

        var transport = host.GetRuntime().Options.AzureEventHubsTransport();
        var listener = transport.Listeners.Single();
        await waitUntilAsync(() => listener.OwnedPartitions.Count() == 4);

        var healthy = await healthOf(host);
        healthy.Status.ShouldBe(TransportHealthStatus.Healthy, healthy.Message);
        healthy.Data!["hub9: partitions"].ShouldBe("0, 1, 2, 3");
        connectionState(host).ShouldBe(TransportConnectionState.Connected);

        store.IsBroken = true;
        await waitUntilAsync(() => listener.Problems.Current.Count > 0);
        var broken = await healthOf(host);
        broken.Status.ShouldBe(TransportHealthStatus.Degraded);
        broken.Message!.ShouldContain("could not share its partitions through the checkpoint store: storage is down");
        connectionState(host).ShouldBe(TransportConnectionState.Connected);

        store.IsBroken = false;
        await waitUntilAsync(() => listener.Problems.Current.Count == 0);

        // Nothing is ever sent here, so only the SDK's report from a quiet partition can end this one
        listener.Problems.Failed(EventHubActivity.Receive, "1", new TimeoutException());
        connectionState(host).ShouldBe(TransportConnectionState.Reconnecting);
        await waitUntilAsync(() => listener.Problems.Current.Count == 0);
        (await healthOf(host)).Status.ShouldBe(TransportHealthStatus.Healthy);

        await host.StopAsync(TestContext.Current.CancellationToken);
        transport.Listeners.ShouldBeEmpty();
    }

    private static TransportConnectionState connectionState(IHost host)
    {
        return host.GetRuntime().Endpoints.FindListeningAgent(AzureEventHubsEndpointUri.Hub("hub9"))
            .ShouldBeOfType<ListeningAgent>().Listener.ShouldBeAssignableTo<IReportConnectionState>()!.ConnectionState;
    }

    [Fact]
    public async Task a_named_broker_sends_and_receives()
    {
        var name = new BrokerName("other");
        var run = Guid.NewGuid().ToString("N");

        using var host = await startAsync(opts =>
        {
            opts.UseAzureEventHubs("Endpoint=sb://localhost:1;SharedAccessKeyName=a;SharedAccessKey=b;UseDevelopmentEmulator=true;");
            opts.AddNamedAzureEventHubsBroker(name, Servers.AzureEventHubsConnectionString)
                .CheckpointToBlobStorage(theCheckpoints).AutoProvision();
            opts.ListenToAzureEventHubOnNamedBroker(name, "hub10");
            opts.PublishMessage<Numbered>().ToAzureEventHubOnNamedBroker(name, "hub10").SendInline();
        });

        await host.MessageBus().PublishAsync(new Numbered(run, 1));
        await NumberedHandler.WaitForAsync(run, 1);

        var health = await healthOf(host, name);
        health.Protocol.ShouldBe("other");
        health.Status.ShouldBe(TransportHealthStatus.Healthy, health.Message);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task waitUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 300 && !condition(); i++) await Task.Delay(50);
        condition().ShouldBeTrue();
    }

    private class BreakableStore(BlobContainerClient container) : BlobCheckpointStore(container)
    {
        public volatile bool IsBroken;

        public override Task<IEnumerable<EventProcessorPartitionOwnership>> ListOwnershipAsync(
            string fullyQualifiedNamespace, string eventHubName, string consumerGroup, CancellationToken cancellationToken)
        {
            return IsBroken
                ? throw new IOException("storage is down")
                : base.ListOwnershipAsync(fullyQualifiedNamespace, eventHubName, consumerGroup, cancellationToken);
        }
    }
}
