using System.Data.Common;
using System.Text.RegularExpressions;
using IntegrationTests;
using Oracle.ManagedDataAccess.Client;
using Wolverine;
using Weasel.Oracle;
using Wolverine.Oracle;
using Wolverine.RabbitMQ;
using Wolverine.Runtime.Partitioning;

namespace ActorTransportTests.Backends;

/// <summary>
///     GH-6954. Actors in Oracle: the message store, the registry and reminders, and lightweight saga tables for document
///     actors. The slots are RabbitMQ queues, named per schema as RabbitMqActors names them (GH-7056:
///     <see cref="OracleQueueActors" /> puts them on Oracle queues instead). An Oracle schema is a user, and the test database has one, so every specification uses it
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

    // GH-7056. Oracle binds :name, by position unless told otherwise, and keeps a Guid as RAW(16)
    public void Translate(DbCommand command) => OracleDialect.Translate(command);

    public object ParameterValue(object value) => OracleDialect.ParameterValue(value);

    public override string ToString() => "Oracle";
}

/// <summary>
///     GH-7056. Actors in Oracle with their slots on Oracle queues (<c>UseShardedOracleQueues</c>). In Oracle a schema is
///     a user: each specification gets one of its own for the message store and another for the queue tables, created
///     by the message store's migration (or <see cref="DropSchemasAsync" />), which the test user may do
/// </summary>
public class OracleQueueActors : IActorBackend
{
    public string SchemaFor(string baseSchema) => RunScope.MySqlDatabase($"{baseSchema}_orq").ToUpperInvariant();

    private static string queuesOf(string schema) => $"{schema}_Q";

    public void PersistMessages(WolverineOptions opts, string schema, bool autoPurgeQueues = true)
    {
        opts.PersistMessagesWithOracle(Servers.OracleConnectionString, schema)
            .EnableMessageTransport(x =>
            {
                x.TransportSchemaName(queuesOf(schema)).AutoProvision();
                if (autoPurgeQueues) x.AutoPurgeOnStartup();
            });
    }

    public GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
        string schema, string name, int slots)
    {
        // The slot queues live in the specification's own transport schema, so the name needs no prefix
        return topology.UseShardedOracleQueues(name, slots);
    }

    public string SlotTopologyName(string schema, string name) => name;

    public async Task<DbConnection> OpenConnectionAsync()
    {
        var conn = new OracleConnection(Servers.OracleConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    // Weasel drops every object in the schema and keeps (or creates) the user: a user with a session still open in
    // the connection pool cannot be dropped
    public async Task DropSchemasAsync(params string[] schemas)
    {
        await using var conn = new OracleConnection(Servers.OracleConnectionString);
        await conn.OpenAsync();
        foreach (var schema in schemas.Where(x => !x.EndsWith("_queues", StringComparison.OrdinalIgnoreCase)))
        {
            await conn.DropSchemaAsync(schema);
            await conn.DropSchemaAsync(queuesOf(schema));
        }
    }

    // GH-7056. Oracle binds :name, by position unless told otherwise, and keeps a Guid as RAW(16)
    public void Translate(DbCommand command) => OracleDialect.Translate(command);

    public object ParameterValue(object value) => OracleDialect.ParameterValue(value);

    public override string ToString() => "Oracle queues";
}

internal static class OracleDialect
{
    public static void Translate(DbCommand command)
    {
        ((OracleCommand)command).BindByName = true;
        command.CommandText = Regex.Replace(command.CommandText, @"@(\w+)", ":$1");
    }

    public static object ParameterValue(object value) => value is Guid guid ? guid.ToByteArray() : value;
}
