using Azure.Messaging.ServiceBus.Administration;
using IntegrationTests;
using Wolverine;
using Wolverine.AzureServiceBus;
using Wolverine.Runtime.Partitioning;

namespace ActorTransportTests.Backends;

// GH-6938. Actors in PostgreSQL, with the actor topology's slots on Azure Service Bus queues in the emulator of
// docker-compose.yml (asb-emulator). Opt-in like Wolverine.AzureServiceBus.Tests: CIActorsAzureServiceBus runs these
// classes, and LocalGate and ActorGate run them only with --gate-with AzureServiceBus. The emulator's connection strings
// come from Servers (ConnectionStrings__azureservicebus and ConnectionStrings__azureservicebus-management, or the
// emulator's well-known local defaults); none is written here

/// <summary>Actors in PostgreSQL, with their slots on Azure Service Bus queues (the emulator)</summary>
public class AzureServiceBusActors : BrokerSlotActors
{
    protected override string Suffix => "asb";

    public override GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts,
        GlobalPartitionedMessageTopology topology, string schema, string name, int slots)
    {
        // A host that cannot provision its queues (the emulator's cap of 50 entities) fails in 30 seconds, not two minutes
        opts.BrokerInitializationTimeout = TimeSpan.FromSeconds(30);

        var asb = opts.UseAzureServiceBusEmulator(Servers.AzureServiceBusConnectionString,
                Servers.AzureServiceBusManagementConnectionString)
            .AutoProvision()
            .AutoPurgeOnStartup();

        // GH-6983. Off the default database, this run's reply and dead letter queues start with its tag as its slot
        // queues do, so EmptyAzureServiceBusEmulator can clear this run's queues and leave another lane's alone
        if (!RunScope.IsDefault) asb.SystemQueuePrefix(RunScope.Tag);

        return topology.UseShardedAzureServiceBusQueues(SlotTopologyName(schema, name), slots);
    }

    public override string ToString() => "Azure Service Bus";
}

/// <summary>
///     An empty emulator for each specification class on Azure Service Bus slots. The emulator holds at most 50 queues and
///     topics, and every host leaves a reply queue of its own behind, so each class starts from nothing rather than
///     inheriting every earlier class's queues
/// </summary>
/// <remarks>
///     On the default database it deletes everything, as Wolverine.AzureServiceBus.Tests does. Off it (a gate lane), it
///     deletes only the queues and topics that start with this run's tag (<see cref="RunScope" />), because another lane
///     of the same unit may be using the emulator at the same moment
/// </remarks>
public sealed class EmptyAzureServiceBusEmulator : IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        if (RunScope.IsDefault)
        {
            await AzureServiceBusEmulatorExtensions.DeleteAllAzureServiceBusObjectsAsync(
                Servers.AzureServiceBusManagementConnectionString, timeout.Token);
            return;
        }

        var client = new ServiceBusAdministrationClient(Servers.AzureServiceBusManagementConnectionString);
        bool ours(string name) => name.StartsWith(RunScope.Tag, StringComparison.OrdinalIgnoreCase);

        await foreach (var topic in client.GetTopicsAsync(timeout.Token))
        {
            if (ours(topic.Name)) await client.DeleteTopicAsync(topic.Name, timeout.Token);
        }

        await foreach (var queue in client.GetQueuesAsync(timeout.Token))
        {
            if (ours(queue.Name)) await client.DeleteQueueAsync(queue.Name, timeout.Token);
        }
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
