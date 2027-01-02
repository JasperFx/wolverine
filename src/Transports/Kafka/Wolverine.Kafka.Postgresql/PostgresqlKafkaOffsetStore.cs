using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;

namespace Wolverine.Kafka.Postgresql;

/// <summary>
/// PostgreSQL-backed <see cref="IKafkaOffsetStore"/> for database-held Kafka
/// consumer offsets (GH-3478). Offsets are stored in an opt-in table that is
/// created on first use; nothing is created unless this store is configured
/// through <c>CommitOffsetsToDatabase</c> / <c>CommitOffsetsToPostgresql</c>.
/// </summary>
/// <remarks>
/// Rows are keyed by broker, tenant, consumer group, topic and partition.
/// A null tenant is stored as an empty string so it can be part of the
/// primary key. Writes are monotonic: a stale writer can never move a
/// stored offset backwards, so a rebalance race can only cause redelivery,
/// never a skipped message. The table is created with
/// <c>CREATE TABLE IF NOT EXISTS</c> on first use, so the connecting role
/// needs CREATE privilege on the schema the first time, or the table must
/// be provisioned ahead of time with the same shape.
/// </remarks>
public sealed partial class PostgresqlKafkaOffsetStore : IKafkaOffsetStore, IAsyncDisposable
{
    public const string DefaultSchemaName = "public";
    public const string DefaultTableName = "wolverine_kafka_offsets";

    private readonly NpgsqlDataSource _dataSource;
    private readonly bool _ownsDataSource;
    private readonly string _qualifiedTableName;
    private readonly string _schemaName;
    private readonly SemaphoreSlim _schemaLock = new(1, 1);
    private volatile bool _schemaEnsured;
    private bool _disposed;

    public PostgresqlKafkaOffsetStore(string connectionString,
        string schemaName = DefaultSchemaName, string tableName = DefaultTableName)
        : this(NpgsqlDataSource.Create(connectionString ??
            throw new ArgumentNullException(nameof(connectionString))),
            schemaName, tableName, ownsDataSource: true)
    {
    }

    public PostgresqlKafkaOffsetStore(NpgsqlDataSource dataSource,
        string schemaName = DefaultSchemaName, string tableName = DefaultTableName)
        : this(dataSource, schemaName, tableName, ownsDataSource: false)
    {
    }

    private PostgresqlKafkaOffsetStore(NpgsqlDataSource dataSource, string schemaName,
        string tableName, bool ownsDataSource)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));
        _ownsDataSource = ownsDataSource;
        _schemaName = validateIdentifier(schemaName, nameof(schemaName));
        var table = validateIdentifier(tableName, nameof(tableName));
        _qualifiedTableName = $"\"{_schemaName}\".\"{table}\"";
    }

    public async ValueTask<IReadOnlyList<KafkaStoredOffset>> LoadAsync(
        KafkaOffsetStoreKey key, IReadOnlyCollection<(string Topic, int Partition)> partitions,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(partitions);
        if (partitions.Count == 0)
        {
            return [];
        }

        await ensureSchemaAsync(cancellationToken).ConfigureAwait(false);

        var topics = new string[partitions.Count];
        var partitionNumbers = new int[partitions.Count];
        var index = 0;
        foreach (var partition in partitions)
        {
            topics[index] = partition.Topic;
            partitionNumbers[index] = partition.Partition;
            index++;
        }

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = $"""
            select topic, partition, next_offset from {_qualifiedTableName}
            where broker = @broker and tenant_id = @tenant_id and group_id = @group_id
              and (topic, partition) in
                  (select * from unnest(@topics, @partitions))
            """;
        addKeyParameters(command, key);
        command.Parameters.Add(new NpgsqlParameter("topics",
            NpgsqlDbType.Array | NpgsqlDbType.Text)
        { Value = topics });
        command.Parameters.Add(new NpgsqlParameter("partitions",
            NpgsqlDbType.Array | NpgsqlDbType.Integer)
        { Value = partitionNumbers });

        var results = new List<KafkaStoredOffset>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken)
            .ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(new KafkaStoredOffset(reader.GetString(0), reader.GetInt32(1),
                reader.GetInt64(2)));
        }

        return results;
    }

    public async ValueTask StoreAsync(KafkaOffsetStoreKey key,
        IReadOnlyCollection<KafkaStoredOffset> offsets, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(offsets);
        if (offsets.Count == 0)
        {
            return;
        }

        await ensureSchemaAsync(cancellationToken).ConfigureAwait(false);

        await using var connection = await _dataSource.OpenConnectionAsync(cancellationToken)
            .ConfigureAwait(false);
        await using var transaction = await connection
            .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);

        foreach (var offset in offsets)
        {
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.CommandText = $"""
                insert into {_qualifiedTableName}
                    (broker, tenant_id, group_id, topic, partition, next_offset, updated_at)
                values (@broker, @tenant_id, @group_id, @topic, @partition, @next_offset, now())
                on conflict (broker, tenant_id, group_id, topic, partition) do update
                set next_offset = greatest(
                        {_qualifiedTableName}.next_offset, excluded.next_offset),
                    updated_at = now()
                """;
            addKeyParameters(command, key);
            command.Parameters.AddWithValue("topic", offset.Topic);
            command.Parameters.AddWithValue("partition", offset.Partition);
            command.Parameters.AddWithValue("next_offset", offset.NextOffset);
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }

        await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ensureSchemaAsync(CancellationToken cancellationToken)
    {
        if (_schemaEnsured)
        {
            return;
        }

        await _schemaLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_schemaEnsured)
            {
                return;
            }

            await using var connection = await _dataSource
                .OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var transaction = await connection
                .BeginTransactionAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.Transaction = transaction;
            command.Parameters.AddWithValue("lock_key", _qualifiedTableName);
            command.CommandText = $"""
                select pg_advisory_xact_lock(hashtext(@lock_key));
                create schema if not exists "{_schemaName}";
                create table if not exists {_qualifiedTableName} (
                    broker text not null,
                    tenant_id text not null,
                    group_id text not null,
                    topic text not null,
                    partition integer not null,
                    next_offset bigint not null,
                    updated_at timestamptz not null default now(),
                    primary key (broker, tenant_id, group_id, topic, partition)
                );
                """;
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            await transaction.CommitAsync(cancellationToken).ConfigureAwait(false);
            _schemaEnsured = true;
        }
        finally
        {
            _schemaLock.Release();
        }
    }

    private static void addKeyParameters(NpgsqlCommand command, KafkaOffsetStoreKey key)
    {
        command.Parameters.AddWithValue("broker", key.Broker);
        command.Parameters.AddWithValue("tenant_id", key.TenantId ?? string.Empty);
        command.Parameters.AddWithValue("group_id", key.GroupId);
    }

    private static string validateIdentifier(string? value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value) || !IdentifierRegex().IsMatch(value))
        {
            throw new ArgumentException(
                "Schema and table names must be plain PostgreSQL identifiers " +
                "(letters, digits and underscores, not starting with a digit).",
                parameterName);
        }

        return value;
    }

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$")]
    private static partial Regex IdentifierRegex();

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _schemaLock.Dispose();
        if (_ownsDataSource)
        {
            await _dataSource.DisposeAsync().ConfigureAwait(false);
        }
    }
}
