using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;

namespace Wolverine.ComplianceTests;

/// <summary>
/// GH-6864. A dead node that owned inbox and outbox rows in every message database of a host -- the main database,
/// tenant databases and ancillary stores -- has every one of them released when the leader ejects it, not later by
/// each database's orphan sweep. Run it against a single-node Balanced host configured by
/// <see cref="ConfigureFastEjection" />: fast health checks, and an orphan sweep and recovery that do not run during the
/// test, so only the ejection can release the rows.
/// </summary>
public static class EjectedNodeReleaseScenario
{
    public static void ConfigureFastEjection(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Balanced;

        // The orphaned message sweep and recovery are slowed down past the end of the test: whatever releases the dead
        // node's rows below is the ejection itself. Turning the durability agents off altogether would also skip
        // building the database control endpoint a Balanced node needs once there is more than one store
        opts.Durability.ScheduledJobFirstExecution = 1.Hours();
        opts.Durability.OrphanedMessageSweepPollingTime = 1.Hours();

        opts.Durability.FirstHealthCheckExecution = 500.Milliseconds();
        opts.Durability.HealthCheckPollingTime = 1.Seconds();
    }

    public static async Task AssertEveryDatabaseIsReleasedAtEjectionAsync(IHost host, int expectedDatabases)
    {
        var runtime = host.GetRuntime();
        var databases = (await runtime.Stores.FindAllAsync()).ToArray();
        databases.Length.ShouldBe(expectedDatabases,
            $"Expected databases: {databases.Select(x => $"{x.Role} {x.Uri}").Join(", ")}");

        // A node that died without deregistering: its row stays behind with a heartbeat long past StaleNodeTimeout
        var nodes = runtime.Storage.Nodes;
        var deadNode = new WolverineNode
        {
            NodeId = Guid.NewGuid(),
            ControlUri = new Uri("fake://dead-node-6864"),
            Description = "dead node 6864"
        };

        var number = await nodes.PersistAsync(deadNode, CancellationToken.None);
        await nodes.OverwriteHealthCheckTimeAsync(deadNode.NodeId, DateTimeOffset.UtcNow.Subtract(1.Hours()));

        foreach (var database in databases)
        {
            var incoming = ObjectMother.Envelope();
            incoming.OwnerId = number;
            incoming.Status = EnvelopeStatus.Incoming;
            incoming.Destination = new Uri("local://ejected6864");
            await database.Inbox.StoreIncomingAsync(incoming);

            var outgoing = ObjectMother.Envelope();
            outgoing.Destination = new Uri("stub://ejected6864");
            outgoing.Status = EnvelopeStatus.Outgoing;
            await database.Outbox.StoreOutgoingAsync(outgoing, number);
        }

        // Precondition: every database really holds rows the dead node owns
        foreach (var database in databases)
        {
            (await ownedByAsync(database, number)).ShouldBe(2, $"Rows owned by node {number} in {database.Uri}");
        }

        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await nodes.LoadNodeAsync(deadNode.NodeId, CancellationToken.None) == null) break;
            await Task.Delay(250.Milliseconds());
        }

        (await nodes.LoadNodeAsync(deadNode.NodeId, CancellationToken.None))
            .ShouldBeNull("The leader never ejected the dead node");

        // The release outside the main database follows the delete in the same health check; give it a moment
        var stillOwned = new List<string>();
        deadline = DateTimeOffset.UtcNow.Add(5.Seconds());
        do
        {
            stillOwned.Clear();
            foreach (var database in databases)
            {
                var owned = await ownedByAsync(database, number);
                if (owned > 0) stillOwned.Add($"{database.Role} {database.Uri}: {owned}");
            }

            if (stillOwned.Count == 0) break;
            await Task.Delay(250.Milliseconds());
        } while (DateTimeOffset.UtcNow < deadline);

        stillOwned.ShouldBeEmpty("Rows still owned by the ejected node");
    }

    private static async Task<int> ownedByAsync(IMessageStore database, int number)
    {
        var incoming = await database.Admin.AllIncomingAsync();
        var outgoing = await database.Admin.AllOutgoingAsync();
        return incoming.Count(x => x.OwnerId == number) + outgoing.Count(x => x.OwnerId == number);
    }
}
