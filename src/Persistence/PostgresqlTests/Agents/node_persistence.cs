using IntegrationTests;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime.Agents;

namespace PostgresqlTests.Agents;

[Collection("marten")]
public class node_persistence : NodePersistenceCompliance
{
    protected override async Task<IMessageStore> buildCleanMessageStore()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();

            await conn.DropSchemaAsync("nodes");

            await conn.CloseAsync();
        }

        var settings = new DatabaseSettings
        {
            ConnectionString = Servers.PostgresConnectionString,
            SchemaName = "nodes",
            Role = MessageStoreRole.Main
        };

        var database = new PostgresqlMessageStore(settings, new DurabilitySettings(),
            NpgsqlDataSource.Create(Servers.PostgresConnectionString),
            NullLogger<PostgresqlMessageStore>.Instance);

        await database.Admin.MigrateAsync();

        _database = database;
        return database;
    }

    private IMessageStore _database = null!;

    // A newer node can write a restriction type this node doesn't know while two releases run side by side. Reading it
    // used to throw, and every heartbeat and assignment evaluation reads the restrictions
    [Fact]
    public async Task a_restriction_this_node_cannot_read_is_skipped()
    {
        var paused = new AgentRestriction(Guid.NewGuid(), new Uri("fake://paused"), AgentRestrictionType.Paused, 0);
        await _database.Nodes.PersistAgentRestrictionsAsync([paused], TestContext.Current.CancellationToken);

        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            await using var insert = new NpgsqlCommand(
                $"insert into nodes.{DatabaseConstants.AgentRestrictionsTableName} (id, uri, type, node) values (@id, 'fake://newer', 'SomethingNewer', 0)",
                conn);
            insert.Parameters.AddWithValue("id", Guid.NewGuid());
            await insert.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        var state = await _database.Nodes.LoadNodeAgentStateAsync(TestContext.Current.CancellationToken);

        state.Restrictions.Current.ShouldHaveSingleItem().AgentUri.ShouldBe(paused.AgentUri);
    }
}