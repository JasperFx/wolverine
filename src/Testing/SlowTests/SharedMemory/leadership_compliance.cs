using Bobcat;
using IntegrationTests;
using Npgsql;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Postgresql;
using Wolverine.Transports.SharedMemory;
using Xunit;
namespace SlowTests.SharedMemory;

[BobcatFeature("Shared-memory queueing leader election")]
public class leadership_compliance: LeadershipElectionCompliance
{
    public leadership_compliance(ITestOutputHelper output) : base(output)
    {
    }

    protected override async Task beforeBuildingHost()
    {
        await SharedMemoryQueueManager.ClearAllAsync();
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await conn.DropSchemaAsync("registry");
        await conn.CloseAsync();
    }

    protected override void configureNode(WolverineOptions options)
    {
        // GH-6904: leave the durability agent on. Turning it off also turns off the database batcher that
        // writes node records (MessageDatabase.EnqueueAsync drops them, by design), so a node configured that
        // way can never pass persist_and_load_node_records. Every other provider's battery runs with it on.
        options.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "registry");
        options.UseSharedMemoryQueueing();
    }
}