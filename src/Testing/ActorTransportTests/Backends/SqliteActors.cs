using System.Collections.Concurrent;
using System.Data.Common;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using Wolverine;
using Wolverine.Runtime.Partitioning;
using Wolverine.Sqlite;

namespace ActorTransportTests.Backends;

/// <summary>
///     GH-7095. Actors in SQLite with their slots on SQLite queues (<c>UseShardedSqliteQueues</c>). SQLite has no schemas,
///     so each specification's schema is a database file of its own, holding both the message store and the queues. A
///     SQLite file has one writer, so only the specifications of a single node in Solo mode run on it
/// </summary>
public class SqliteQueueActors : IActorBackend
{
    private static readonly string Directory = createDirectory();

    private readonly ConcurrentDictionary<string, string> _files = new();

    // Of this process, so no other run ever has these files open. Gone when it exits
    private static string createDirectory()
    {
        var directory = System.IO.Directory.CreateTempSubdirectory("actor-tests-sqlite-").FullName;
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            try
            {
                System.IO.Directory.Delete(directory, true);
            }
            catch (IOException)
            {
                // A file still open is the temp directory's to clean up
            }
        };

        return directory;
    }

    public string SchemaFor(string baseSchema)
    {
        _files[baseSchema] = Path.Combine(Directory, baseSchema + ".db");
        return baseSchema;
    }

    private string connectionStringFor(string schema) => $"Data Source={_files[schema]}";

    public void PersistMessages(WolverineOptions opts, string schema, bool autoPurgeQueues = true)
    {
        var transport = opts.UseSqlitePersistenceAndTransport(connectionStringFor(schema)).AutoProvision();
        if (autoPurgeQueues) transport.AutoPurgeOnStartup();
    }

    public GlobalPartitionedMessageTopology UseSlots(WolverineOptions opts, GlobalPartitionedMessageTopology topology,
        string schema, string name, int slots)
    {
        // The slot queues live in the specification's own file, so the name needs no prefix
        return topology.UseShardedSqliteQueues(name, slots);
    }

    public string SlotTopologyName(string schema, string name) => name;

    /// <summary>Each specification's file attached under the name of its schema, so <c>{schema}.wolverine_actors</c> is a table of it</summary>
    public async Task<DbConnection> OpenConnectionAsync()
    {
        var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync();

        foreach (var (schema, file) in _files.Where(x => File.Exists(x.Value)))
        {
            await using var attach = conn.CreateCommand();
            attach.CommandText = $"attach database @file as {schema}";
            attach.Parameters.AddWithValue("@file", file);
            await attach.ExecuteNonQueryAsync();
        }

        return conn;
    }

    public Task DropSchemasAsync(params string[] schemas)
    {
        // The queues are in the schema's own file, so there is no "{schema}_queues" to drop
        foreach (var schema in schemas.Where(_files.ContainsKey))
        {
            // A connection left in the pool would keep the deleted file alive
            using (var pooled = new SqliteConnection(connectionStringFor(schema)))
            {
                SqliteConnection.ClearPool(pooled);
            }

            foreach (var suffix in new[] { "", "-wal", "-shm" })
            {
                File.Delete(_files[schema] + suffix);
            }
        }

        return Task.CompletedTask;
    }

    // Ids are kept as text, in lower case in the saga and queue tables and in upper case in the inbox
    public object ParameterValue(object value) => value is Guid guid ? guid.ToString() : value;

    public void Translate(DbCommand command) =>
        command.CommandText = Regex.Replace(command.CommandText, @"= @(\w+)", "= @$1 collate nocase");

    // The saga storage takes SQLite's one write lock before the handler runs (Microsoft.Data.Sqlite begins a transaction
    // with BEGIN IMMEDIATE) and keeps it until the actor is saved
    public string RunningHandlerBlocksOtherWrites =>
        "On SQLite a running actor holds the database's one write lock, so nothing is sent, received or saved until its handler ends";

    public override string ToString() => "SQLite queues";
}
