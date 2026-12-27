using System.Data.Common;
using IntegrationTests;
using Oracle.ManagedDataAccess.Client;
using Wolverine;
using Wolverine.Oracle;
using Wolverine.RabbitMQ;
using Wolverine.Runtime.Partitioning;

namespace ActorTests.Backends;

/// <summary>
///     GH-6954. Actors in Oracle: the message store, the registry and reminders, and lightweight saga tables for document
///     actors. There are no sharded Oracle queues, so the slots are RabbitMQ queues, named per schema as RabbitMqActors
///     names them. An Oracle schema is a user, and the test database has one, so every specification uses it
/// </summary>
public class OracleActors : IActorBackend
{
    public const string Schema = "WOLVERINE";

    public string SchemaFor(string baseSchema) => Schema;

    public void PersistMessages(WolverineOptions opts, string schema, bool autoPurgeQueues = true)
    {
        opts.PersistMessagesWithOracle(Servers.OracleConnectionString, schema);
    }

    public GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
        string schema, string name, int slots)
    {
        opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
        return topology.UseShardedRabbitQueues(SlotTopologyName(schema, name), slots);
    }

    public string SlotTopologyName(string schema, string name) => RunScope.BrokerName($"actors-oracle-{name}");

    public async Task<DbConnection> OpenConnectionAsync()
    {
        var conn = new OracleConnection(Servers.OracleConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    // The one schema is the database's own user, and is never dropped
    public Task DropSchemasAsync(params string[] schemas) => Task.CompletedTask;

    public override string ToString() => "Oracle";
}
