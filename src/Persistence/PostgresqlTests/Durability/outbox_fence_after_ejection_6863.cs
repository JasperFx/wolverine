using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace PostgresqlTests.Durability;

/// <summary>
/// GH-6863. A node that finds its row gone -- a peer ejected it while it was paused -- drops the outgoing envelopes it
/// held in memory (its outbox fence) and releases its own outbox rows, so the envelopes whose rows were written after
/// the ejection released everything are recovered and sent once instead of being stranded. Its inbox rows are not
/// released again: the messages it is still handling stay with it.
/// </summary>
public class outbox_fence_after_ejection_6863 : IAsyncLifetime
{
    private readonly string theSchema = $"fence6863_{Guid.NewGuid().ToString("N")[..8]}";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Balanced;

                // No recovery, so whatever releases the rows below is the fence itself
                opts.Durability.DurabilityAgentEnabled = false;
                opts.Durability.FirstHealthCheckExecution = 500.Milliseconds();
                opts.Durability.HealthCheckPollingTime = 1.Seconds();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, theSchema);
                opts.Services.AddResourceSetupOnStartup();
                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task an_ejected_node_releases_its_outbox_rows_but_not_its_inbox_rows()
    {
        var runtime = _host.GetRuntime();
        var number = runtime.DurabilitySettings.AssignedNodeNumber;
        number.ShouldBeGreaterThan(0);

        // Written after the ejection released the node's rows, so they are still the node's own
        var outgoing = ObjectMother.Envelope();
        outgoing.Destination = new Uri("stub://fence6863");
        outgoing.Status = EnvelopeStatus.Outgoing;
        await runtime.Storage.Outbox.StoreOutgoingAsync(outgoing, number);

        var incoming = ObjectMother.Envelope();
        incoming.OwnerId = number;
        incoming.Status = EnvelopeStatus.Incoming;
        incoming.Destination = new Uri("local://fence6863");
        await runtime.Storage.Inbox.StoreIncomingAsync(incoming);

        runtime.DurabilitySettings.OutboxFence.ShouldBe(0);

        // A peer ejects this node: its row is deleted while it is still running
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await conn.CreateCommand($"delete from {theSchema}.wolverine_nodes where id = :id")
                .With("id", runtime.Options.UniqueNodeId)
                .ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (runtime.DurabilitySettings.OutboxFence > 0 &&
                (await runtime.Storage.Admin.AllOutgoingAsync()).Single(x => x.Id == outgoing.Id).OwnerId == 0)
            {
                break;
            }

            await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        }

        // Both heartbeat paths may notice the ejection, and either one raising the fence is enough
        runtime.DurabilitySettings.OutboxFence.ShouldBeGreaterThan(0);

        // Released for recovery, so it is sent once by whichever node recovers it
        (await runtime.Storage.Admin.AllOutgoingAsync()).Single(x => x.Id == outgoing.Id).OwnerId.ShouldBe(0);

        // Still this node's: it may be handling that message right now
        (await runtime.Storage.Admin.AllIncomingAsync()).Single(x => x.Id == incoming.Id).OwnerId.ShouldBe(number);

        // And the node rejoined under the same number, as it always has
        (await runtime.Storage.Nodes.LoadNodeAsync(runtime.Options.UniqueNodeId, TestContext.Current.CancellationToken))
            .ShouldNotBeNull().AssignedNodeNumber.ShouldBe(number);
    }
}
