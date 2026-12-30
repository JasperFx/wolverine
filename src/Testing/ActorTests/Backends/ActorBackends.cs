using System.Data.Common;
using System.Text;
using IntegrationTests;
using Microsoft.Data.SqlClient;
using Npgsql;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.Runtime.Partitioning;
using Wolverine.SqlServer;

namespace ActorTests.Backends;

/// <summary>
///     Where an actor specification runs: the message store that keeps actor state (for document actors), the
///     registry and reminders, and the transport of the actor topology's slots. Every specification is an abstract
///     class generic over its backend, with one small concrete class per backend it runs on: PostgreSQL and SQL Server
///     here, every other slot transport in ActorTransportTests (GH-7095). A new backend (CosmosDb, another transport) is
///     one more implementation and one more concrete class per specification.
/// </summary>
public interface IActorBackend
{
    /// <summary>The schema (or prefix) a specification uses on this backend, so backends never share one</summary>
    string SchemaFor(string baseSchema);

    /// <summary>The message store, and the database queue transport where the backend's slots use one</summary>
    void PersistMessages(WolverineOptions opts, string schema, bool autoPurgeQueues = true);

    /// <summary>Put the actor topology's slots on this backend's transport</summary>
    GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
        string schema, string name, int slots);

    /// <summary>The name the actor topology built by <see cref="UseSlots" /> gets</summary>
    string SlotTopologyName(string schema, string name);

    /// <summary>An open connection to the message store's database</summary>
    Task<DbConnection> OpenConnectionAsync();

    Task DropSchemasAsync(params string[] schemas);

    /// <summary>
    ///     Put a command of <see cref="ActorDatabase" />, whose parameters are written as <c>@name</c>, in the words of
    ///     this backend's database. Npgsql, SqlClient and MySqlConnector take it as it is
    /// </summary>
    void Translate(DbCommand command)
    {
    }

    /// <summary>
    ///     GH-7095. Why this backend cannot run a test that needs the application to write to the database while an actor's
    ///     handler is still running, or null when it can. See <see cref="ActorDatabase.SkipWhenARunningHandlerBlocksOtherWrites" />
    /// </summary>
    string? RunningHandlerBlocksOtherWrites => null;

    /// <summary>A parameter's value as this backend's database keeps it. Most ADO.NET providers take it as it is</summary>
    object ParameterValue(object value) => value;
}

/// <summary>Actors in PostgreSQL, with their slots on PostgreSQL queues</summary>
public class PostgresqlActors : IActorBackend
{
    public virtual string SchemaFor(string baseSchema) => baseSchema;

    public virtual void PersistMessages(WolverineOptions opts, string schema, bool autoPurgeQueues = true)
    {
        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, schema)
            .EnableMessageTransport(x =>
            {
                x.TransportSchemaName($"{schema}_queues").AutoProvision();
                if (autoPurgeQueues) x.AutoPurgeOnStartup();
            });
    }

    public virtual GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts,
        GlobalPartitionedMessageTopology topology, string schema, string name, int slots)
    {
        // The slot queues live in the specification's own transport schema, so the name needs no prefix
        return topology.UseShardedPostgresqlQueues(name, slots);
    }

    public virtual string SlotTopologyName(string schema, string name) => name;

    public async Task<DbConnection> OpenConnectionAsync()
    {
        var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    public async Task DropSchemasAsync(params string[] schemas)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        foreach (var schema in schemas)
        {
            await Weasel.Postgresql.SchemaObjectsExtensions.DropSchemaAsync(conn, schema);
        }
    }

    public override string ToString() => "PostgreSQL";
}

/// <summary>
///     Actors in PostgreSQL, with their slots on Rabbit MQ queues. Rabbit MQ queue names belong to the broker and the
///     vhost, not to a database schema, so each specification's schema gets slot queues of its own
/// </summary>
public class RabbitMqActors : PostgresqlActors
{
    public override string SchemaFor(string baseSchema) => $"{baseSchema}_rmq";

    public override GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts,
        GlobalPartitionedMessageTopology topology, string schema, string name, int slots)
    {
        opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
        return topology.UseShardedRabbitQueues(SlotTopologyName(schema, name), slots);
    }

    public override string SlotTopologyName(string schema, string name) =>
        RunScope.BrokerName($"actors-{schema.Replace('_', '-')}-{name}");

    public override string ToString() => "Rabbit MQ";
}

/// <summary>Actors in SQL Server, with their slots on SQL Server queues</summary>
public class SqlServerActors : IActorBackend
{
    public string SchemaFor(string baseSchema) => baseSchema;

    public void PersistMessages(WolverineOptions opts, string schema, bool autoPurgeQueues = true)
    {
        var transport = opts.UseSqlServerPersistenceAndTransport(Servers.SqlServerConnectionString, schema,
            transportSchema: $"{schema}_queues").AutoProvision();
        if (autoPurgeQueues) transport.AutoPurgeOnStartup();
    }

    public GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
        string schema, string name, int slots)
    {
        return topology.UseShardedSqlServerQueues(name, slots);
    }

    public string SlotTopologyName(string schema, string name) => name;

    public async Task<DbConnection> OpenConnectionAsync()
    {
        var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    public async Task DropSchemasAsync(params string[] schemas)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        foreach (var schema in schemas)
        {
            await Weasel.SqlServer.SchemaObjectsExtensions.DropSchemaAsync(conn, schema);
        }
    }

    public override string ToString() => "SQL Server";
}

/// <summary>
///     Store-neutral reads and writes for the specifications that look at the database directly. Parameters are
///     written as <c>@name</c>; a database that wants something else says so in <see cref="IActorBackend.Translate" />
/// </summary>
public static class ActorDatabase
{
    /// <summary>The first line of a test that sends to, or controls, the application while an actor's handler is still running</summary>
    public static void SkipWhenARunningHandlerBlocksOtherWrites(this IActorBackend backend) =>
        Assert.SkipWhen(backend.RunningHandlerBlocksOtherWrites != null, backend.RunningHandlerBlocksOtherWrites ?? "");

    public static async Task<int> ExecuteAsync(this IActorBackend backend, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await backend.OpenConnectionAsync();
        await using var cmd = command(backend, conn, sql, parameters);
        return await cmd.ExecuteNonQueryAsync();
    }

    public static async Task<object?> ScalarAsync(this IActorBackend backend, string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await backend.OpenConnectionAsync();
        await using var cmd = command(backend, conn, sql, parameters);
        var value = await cmd.ExecuteScalarAsync();
        return value is DBNull ? null : value;
    }

    /// <summary>
    ///     One integer member of a lightweight saga's stored JSON body: jsonb on PostgreSQL, UTF-8 bytes on SQL Server
    /// </summary>
    public static async Task<int?> ReadSagaMemberAsync(this IActorBackend backend, string schema, string table,
        object id, string member)
    {
        var raw = await backend.ScalarAsync($"select body from {schema}.{table} where id = @id", ("id", id));
        if (raw == null) return null;

        var json = raw is byte[] bytes ? Encoding.UTF8.GetString(bytes) : raw.ToString()!;
        using var document = System.Text.Json.JsonDocument.Parse(json);
        return document.RootElement.GetProperty(member).GetInt32();
    }

    private static DbCommand command(IActorBackend backend, DbConnection conn, string sql,
        (string Name, object Value)[] parameters)
    {
        var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            var parameter = cmd.CreateParameter();
            parameter.ParameterName = name;
            parameter.Value = backend.ParameterValue(value);
            cmd.Parameters.Add(parameter);
        }

        backend.Translate(cmd);
        return cmd;
    }
}
