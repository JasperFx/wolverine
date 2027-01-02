using System.Data;
using System.Text.RegularExpressions;
using Npgsql;
using NpgsqlTypes;
using Wolverine.Persistence;

namespace Wolverine.ClaimCheck.Postgresql;

/// <summary>
/// PostgreSQL database-LOB backed <see cref="IClaimCheckStore"/>. Each claim check payload is
/// stored as a single <c>bytea</c> row in a Wolverine-managed table in the application's own
/// PostgreSQL database — the zero-new-infrastructure option for critter-stack users, requiring no
/// S3 / Azure / GCS account. The <see cref="ClaimCheckToken.Id"/> maps to the row's primary key.
/// </summary>
public class PostgresqlClaimCheckStore : IClaimCheckStoreWithExpiration, IStreamingClaimCheckStore
{
    // Postgres identifiers we build DDL/DML for are validated against this so the schema/table
    // names (which come from configuration) can be safely embedded in quoted identifiers.
    private static readonly Regex _identifier = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);

    private readonly NpgsqlDataSource _dataSource;
    private readonly string _schemaName;
    private readonly string _tableName;
    private readonly string _qualifiedTable;
    private readonly string _createdIndexName;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private bool _provisioned;

    /// <summary>The default schema used when none is supplied.</summary>
    public const string DefaultSchemaName = "public";

    /// <summary>The default table name used when none is supplied.</summary>
    public const string DefaultTableName = "wolverine_claim_check";

    /// <summary>
    /// Create a new claim check store backed by a PostgreSQL <c>bytea</c> table.
    /// </summary>
    /// <param name="dataSource">Data source for the target PostgreSQL database.</param>
    /// <param name="schemaName">Schema that owns the claim check table. Created on first use if missing.</param>
    /// <param name="tableName">Name of the claim check table. Created on first use if missing.</param>
    public PostgresqlClaimCheckStore(
        NpgsqlDataSource dataSource,
        string schemaName = DefaultSchemaName,
        string tableName = DefaultTableName)
    {
        _dataSource = dataSource ?? throw new ArgumentNullException(nameof(dataSource));

        if (string.IsNullOrWhiteSpace(schemaName) || !_identifier.IsMatch(schemaName))
        {
            throw new ArgumentException(
                "Schema name must be a simple PostgreSQL identifier (letters, digits, underscores; not starting with a digit)",
                nameof(schemaName));
        }

        if (string.IsNullOrWhiteSpace(tableName) || !_identifier.IsMatch(tableName))
        {
            throw new ArgumentException(
                "Table name must be a simple PostgreSQL identifier (letters, digits, underscores; not starting with a digit)",
                nameof(tableName));
        }

        _schemaName = schemaName;
        _tableName = tableName;
        _qualifiedTable = $"\"{schemaName}\".\"{tableName}\"";
        _createdIndexName = $"\"{tableName}_created_idx\"";
    }

    /// <summary>The schema that owns the claim check table.</summary>
    public string SchemaName => _schemaName;

    /// <summary>The claim check table name.</summary>
    public string TableName => _tableName;

    public async Task<ClaimCheckToken> StoreAsync(
        ReadOnlyMemory<byte> payload,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        assertContentType(contentType);

        return await insertAsync(payload.ToArray(), payload.Length, contentType, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Store everything from the current position of <paramref name="payload"/> to its end. PostgreSQL is told the
    /// length of a value before its content, so a stream that cannot seek is written to a temporary file first,
    /// and sent from there.
    /// </summary>
    public async Task<ClaimCheckToken> StoreAsync(
        Stream payload,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(payload);
        assertContentType(contentType);

        if (payload.CanSeek)
        {
            return await insertAsync(payload, payload.Length - payload.Position, contentType, cancellationToken)
                .ConfigureAwait(false);
        }

        // Npgsql would take the stream as it is, and read all of it into memory to learn its length
        var file = openTemporaryFile();
        await using (file.ConfigureAwait(false))
        {
            await payload.CopyToAsync(file, cancellationToken).ConfigureAwait(false);
            file.Position = 0;

            return await insertAsync(file, file.Length, contentType, cancellationToken).ConfigureAwait(false);
        }
    }

    private static FileStream openTemporaryFile()
    {
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose
        };

        if (!OperatingSystem.IsWindows())
        {
            // The temporary folder is shared there, and the default lets every user of the machine read the file
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        return new FileStream(
            Path.Combine(Path.GetTempPath(), $"wolverine-claim-check-{Guid.NewGuid():N}.tmp"), options);
    }

    private static void assertContentType(string contentType)
    {
        if (string.IsNullOrEmpty(contentType))
        {
            throw new ArgumentException("contentType must be provided", nameof(contentType));
        }
    }

    // body is what Npgsql takes for a bytea: an array, or a seekable stream, which it sends as it reads it
    private async Task<ClaimCheckToken> insertAsync(
        object body,
        long length,
        string contentType,
        CancellationToken cancellationToken)
    {
        await ensureProvisionedAsync(cancellationToken).ConfigureAwait(false);

        var id = Guid.NewGuid().ToString("N");

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        // created is written explicitly rather than left to the column default. The default is
        // `now() at time zone 'utc'`, which yields a timestamp WITHOUT time zone holding UTC wall clock
        // and is then re-interpreted in the session's time zone on the way into the timestamptz column --
        // so on any non-UTC session the stored value is skewed by the offset. The expiration sweep
        // (GH-3509) compares against a true UTC cutoff, so it needs a true UTC value here. Setting it on
        // the insert also fixes tables that were already provisioned with the old default.
        cmd.CommandText =
            $"insert into {_qualifiedTable} (id, content_type, body, length, created) " +
            "values (@id, @ct, @body, @len, @created)";
        cmd.Parameters.AddWithValue("id", id);
        cmd.Parameters.AddWithValue("ct", contentType);
        cmd.Parameters.Add(new NpgsqlParameter("body", NpgsqlDbType.Bytea) { Value = body });
        cmd.Parameters.AddWithValue("len", length);
        cmd.Parameters.Add(new NpgsqlParameter("created", NpgsqlDbType.TimestampTz)
            // wall clock: this store is built in configuration, not by the container, and has no InternalsVisibleTo
            // into Wolverine, so it cannot see the application's TimeProvider; ClaimCheckSweeper's cutoff must match
            { Value = DateTime.UtcNow });

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

        return new ClaimCheckToken(id, contentType, length);
    }

    public async Task<ReadOnlyMemory<byte>> LoadAsync(
        ClaimCheckToken token,
        CancellationToken cancellationToken = default)
    {
        if (token is null)
        {
            throw new ArgumentNullException(nameof(token));
        }

        await ensureProvisionedAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select body from {_qualifiedTable} where id = @id";
        cmd.Parameters.AddWithValue("id", token.Id);

        var result = await cmd.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false);
        if (result is null || result is DBNull)
        {
            throw missingPayload(token);
        }

        return (byte[])result;
    }

    /// <summary>
    /// Open a payload for reading. The stream holds a connection of its own until it is disposed.
    /// </summary>
    public async Task<Stream> OpenReadAsync(
        ClaimCheckToken token,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(token);

        await ensureProvisionedAsync(cancellationToken).ConfigureAwait(false);

        var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        NpgsqlCommand? cmd = null;
        NpgsqlDataReader? reader = null;
        try
        {
            cmd = conn.CreateCommand();
            cmd.CommandText = $"select body from {_qualifiedTable} where id = @id";
            cmd.Parameters.AddWithValue("id", token.Id);

            // Without SequentialAccess the reader buffers the whole row before handing any of it over
            reader = await cmd
                .ExecuteReaderAsync(CommandBehavior.SequentialAccess | CommandBehavior.SingleRow, cancellationToken)
                .ConfigureAwait(false);

            if (!await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
            {
                throw missingPayload(token);
            }

            var body = await reader.GetStreamAsync(0, cancellationToken).ConfigureAwait(false);

            return new ClaimCheckReadStream(body, reader, cmd, conn);
        }
        catch
        {
            if (reader is not null)
            {
                await reader.DisposeAsync().ConfigureAwait(false);
            }

            if (cmd is not null)
            {
                await cmd.DisposeAsync().ConfigureAwait(false);
            }

            await conn.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private KeyNotFoundException missingPayload(ClaimCheckToken token)
        => new($"No claim check payload found in {_qualifiedTable} for token id '{token.Id}'.");

    public async Task DeleteAsync(ClaimCheckToken token, CancellationToken cancellationToken = default)
    {
        if (token is null)
        {
            throw new ArgumentNullException(nameof(token));
        }

        await ensureProvisionedAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        // Deleting a missing row is a no-op, so DeleteAsync is naturally idempotent.
        cmd.CommandText = $"delete from {_qualifiedTable} where id = @id";
        cmd.Parameters.AddWithValue("id", token.Id);

        await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// GH-3509 sweep support. The <c>ctid</c> sub-select is what lets a plain <c>delete</c> honour a
    /// <c>limit</c> — PostgreSQL has no <c>delete ... limit</c> — so one pass removes a bounded batch
    /// rather than locking every expired row at once.
    /// </summary>
    public async Task<int> DeleteExpiredPayloadsAsync(
        DateTimeOffset cutoff,
        int maxCount,
        CancellationToken cancellationToken = default)
    {
        if (maxCount <= 0)
        {
            return 0;
        }

        await ensureProvisionedAsync(cancellationToken).ConfigureAwait(false);

        await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"delete from {_qualifiedTable} where ctid in " +
            $"(select ctid from {_qualifiedTable} where created < @cutoff limit @max)";
        cmd.Parameters.AddWithValue("cutoff", cutoff.UtcDateTime);
        cmd.Parameters.AddWithValue("max", maxCount);

        return await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task ensureProvisionedAsync(CancellationToken cancellationToken)
    {
        if (_provisioned)
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_provisioned)
            {
                return;
            }

            await using var conn = await _dataSource.OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                $"create schema if not exists \"{_schemaName}\";" +
                $"create table if not exists {_qualifiedTable} (" +
                "id text primary key, " +
                "content_type text not null, " +
                "body bytea not null, " +
                "length bigint not null, " +
                "created timestamptz not null default now());" +
                // GH-3509: the expiration sweep filters on created, and every row here is a large
                // payload -- without this index the sweep seq-scans the whole table on every pass.
                $"create index if not exists {_createdIndexName} on {_qualifiedTable} (created);";

            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);

            _provisioned = true;
        }
        finally
        {
            _gate.Release();
        }
    }
}
