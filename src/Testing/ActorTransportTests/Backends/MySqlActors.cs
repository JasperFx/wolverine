using System.Data.Common;
using IntegrationTests;
using MySqlConnector;
using Wolverine;
using Wolverine.MySql;
using Wolverine.RabbitMQ;
using Wolverine.Runtime.Partitioning;

namespace ActorTransportTests.Backends;

/// <summary>
///     GH-6953. Actors in MySQL: the message store, the registry and reminders, and lightweight saga tables for document
///     actors. The slots are RabbitMQ queues, named per schema as RabbitMqActors names them (GH-7046:
///     <see cref="MySqlQueueActors" /> puts them on MySQL queues instead). A MySQL schema is a database
/// </summary>
public class MySqlActors : IActorBackend
{
    /// <summary>A MySQL schema is a database on the server, so its name carries the run's tag (GH-6983, RunScope)</summary>
    public string SchemaFor(string baseSchema) => RunScope.MySqlDatabase($"{baseSchema}_mysql");

    public void PersistMessages(WolverineOptions opts, string schema, bool autoPurgeQueues = true)
    {
        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, schema);
    }

    public GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
        string schema, string name, int slots)
    {
        opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
        return topology.UseShardedRabbitQueues(SlotTopologyName(schema, name), slots);
    }

    // The schema already carries the run's tag
    public string SlotTopologyName(string schema, string name) => $"actors-{schema.Replace('_', '-')}-{name}";

    public async Task<DbConnection> OpenConnectionAsync()
    {
        var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    public async Task DropSchemasAsync(params string[] schemas)
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        foreach (var schema in schemas)
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"drop database if exists `{schema}`";
            await cmd.ExecuteNonQueryAsync();
        }
    }

    public override string ToString() => "MySQL";
}

/// <summary>
///     GH-7046. Actors in MySQL with their slots on MySQL queues (<c>UseShardedMySqlQueues</c>), in a database of their
///     own beside the message store's
/// </summary>
public class MySqlQueueActors : IActorBackend
{
    public string SchemaFor(string baseSchema) => RunScope.MySqlDatabase($"{baseSchema}_myq");

    private static string queuesOf(string schema) => $"{schema}_q";

    public void PersistMessages(WolverineOptions opts, string schema, bool autoPurgeQueues = true)
    {
        var transport = opts.UseMySqlPersistenceAndTransport(Servers.MySqlConnectionString, schema,
            transportSchema: queuesOf(schema)).AutoProvision();
        if (autoPurgeQueues) transport.AutoPurgeOnStartup();
    }

    public GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
        string schema, string name, int slots)
    {
        // The slot queues live in the specification's own transport database, so the name needs no prefix
        return topology.UseShardedMySqlQueues(name, slots);
    }

    public string SlotTopologyName(string schema, string name) => name;

    public async Task<DbConnection> OpenConnectionAsync()
    {
        var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    public async Task DropSchemasAsync(params string[] schemas)
    {
        await using var conn = new MySqlConnection(Servers.MySqlConnectionString);
        await conn.OpenAsync();
        foreach (var schema in schemas)
        {
            foreach (var database in new[] { schema, queuesOf(schema) })
            {
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = $"drop database if exists `{database}`";
                await cmd.ExecuteNonQueryAsync();
            }
        }
    }

    public override string ToString() => "MySQL queues";
}
