using System.Collections;
using System.Data.Common;
using Microsoft.Data.Sqlite;
using Wolverine.RDBMS;

namespace SqliteTests;

/// <summary>
/// GH-6806. <c>PersistedCounts.OldestOutgoing</c> used to come from <c>ExecuteScalar</c> and a switch on
/// <see cref="DateTimeOffset" />, <see cref="DateTime" /> and <see cref="string" />. Npgsql with the
/// NodaTime plugin hands <c>timestamptz</c> back as <c>NodaTime.Instant</c>, which missed every arm and
/// left the head unmeasured. These tests pin the reader path that asks for <see cref="DateTimeOffset" />
/// instead, including the provider shapes the switch still has to cover.
/// </summary>
public class oldest_outgoing_timestamp_reader_6806
{
    private static readonly DateTimeOffset Expected =
        new(2026, 9, 23, 19, 26, 15, TimeSpan.Zero);

    [Fact]
    public async Task no_rows_means_no_head()
    {
        var table = new System.Data.DataTable();
        table.Columns.Add("ts", typeof(DateTimeOffset));
        await using var reader = table.CreateDataReader();

        (await DatabasePersistence.ReadOldestOutgoingTimestampAsync(reader, TestContext.Current.CancellationToken))
            .ShouldBeNull();
    }

    [Fact]
    public async Task dbnull_means_an_empty_outbox()
    {
        var table = new System.Data.DataTable();
        table.Columns.Add("ts", typeof(object));
        table.Rows.Add(DBNull.Value);
        await using var reader = table.CreateDataReader();

        (await DatabasePersistence.ReadOldestOutgoingTimestampAsync(reader, TestContext.Current.CancellationToken))
            .ShouldBeNull();
    }

    [Fact]
    public async Task datetimeoffset_is_read_from_the_reader()
    {
        var table = new System.Data.DataTable();
        table.Columns.Add("ts", typeof(DateTimeOffset));
        table.Rows.Add(Expected);
        await using var reader = table.CreateDataReader();

        (await DatabasePersistence.ReadOldestOutgoingTimestampAsync(reader, TestContext.Current.CancellationToken))
            .ShouldBe(Expected);
    }

    [Fact]
    public async Task unspecified_datetime_is_read_as_utc()
    {
        var unspecified = DateTime.SpecifyKind(Expected.UtcDateTime, DateTimeKind.Unspecified);
        var table = new System.Data.DataTable();
        table.Columns.Add("ts", typeof(DateTime));
        table.Rows.Add(unspecified);
        await using var reader = table.CreateDataReader();

        // SQL Server datetime2 cannot be retrieved as DateTimeOffset, so this is the fallback arm
        (await DatabasePersistence.ReadOldestOutgoingTimestampAsync(reader, TestContext.Current.CancellationToken))
            .ShouldBe(Expected);
    }

    [Fact]
    public async Task sqlite_text_timestamp_is_read_as_utc()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        await using (var setup = conn.CreateCommand())
        {
            setup.CommandText = "create table t(ts TEXT); insert into t values ('2026-09-23 19:26:15');";
            await setup.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select min(ts) from t";
        await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);

        (await DatabasePersistence.ReadOldestOutgoingTimestampAsync(reader, TestContext.Current.CancellationToken))
            .ShouldBe(Expected);
    }

    [Fact]
    public async Task sqlite_empty_min_is_dbnull()
    {
        await using var conn = new SqliteConnection("Data Source=:memory:");
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        await using (var setup = conn.CreateCommand())
        {
            setup.CommandText = "create table t(ts TEXT);";
            await setup.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select min(ts) from t";
        await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);

        (await DatabasePersistence.ReadOldestOutgoingTimestampAsync(reader, TestContext.Current.CancellationToken))
            .ShouldBeNull();
    }

    /// <summary>
    /// Stand-in for Npgsql's NodaTime plugin: the reader's default type is not a BCL timestamp, but
    /// <c>GetFieldValue&lt;DateTimeOffset&gt;</c> still returns the instant.
    /// </summary>
    [Fact]
    public async Task plugin_mapped_timestamp_is_read_as_datetimeoffset()
    {
        await using var reader = new PluginMappedTimestampReader(new PluginTimestamp(), Expected);

        (await DatabasePersistence.ReadOldestOutgoingTimestampAsync(reader, TestContext.Current.CancellationToken))
            .ShouldBe(Expected);
    }

    [Fact]
    public async Task unreadable_value_is_not_measured()
    {
        await using var reader = new PluginMappedTimestampReader(new PluginTimestamp(), fieldValue: null);

        (await DatabasePersistence.ReadOldestOutgoingTimestampAsync(reader, TestContext.Current.CancellationToken))
            .ShouldBeNull();
    }

    private sealed class PluginTimestamp;

    /// <summary>
    /// One-row reader whose <see cref="GetValue" /> is a provider-specific type, matching Npgsql +
    /// NodaTime, while <see cref="GetFieldValue{T}" /> can still produce a <see cref="DateTimeOffset" />.
    /// </summary>
    private sealed class PluginMappedTimestampReader : DbDataReader
    {
        private readonly object _raw;
        private readonly DateTimeOffset? _fieldValue;
        private bool _read;
        private bool _closed;

        public PluginMappedTimestampReader(object raw, DateTimeOffset? fieldValue)
        {
            _raw = raw;
            _fieldValue = fieldValue;
        }

        public override int FieldCount => 1;
        public override bool HasRows => true;
        public override bool IsClosed => _closed;
        public override int RecordsAffected => 0;
        public override int Depth => 0;
        public override object this[int ordinal] => GetValue(ordinal);
        public override object this[string name] => GetValue(0);

        public override bool Read()
        {
            if (_read) return false;
            _read = true;
            return true;
        }

        public override Task<bool> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(Read());

        public override bool IsDBNull(int ordinal) => false;

        public override object GetValue(int ordinal) => _raw;

        public override T GetFieldValue<T>(int ordinal)
        {
            if (typeof(T) == typeof(DateTimeOffset) && _fieldValue.HasValue)
            {
                return (T)(object)_fieldValue.Value;
            }

            throw new InvalidCastException(
                $"Cannot read {_raw.GetType().FullName} as {typeof(T).FullName}");
        }

        public override Type GetFieldType(int ordinal) => _raw.GetType();
        public override string GetDataTypeName(int ordinal) => _raw.GetType().Name;
        public override string GetName(int ordinal) => "ts";
        public override int GetOrdinal(string name) => 0;
        public override int GetValues(object[] values)
        {
            values[0] = _raw;
            return 1;
        }

        public override bool NextResult() => false;
        public override IEnumerator GetEnumerator() => new object[] { _raw }.GetEnumerator();

        public override void Close() => _closed = true;

        public override bool GetBoolean(int ordinal) => throw new NotSupportedException();
        public override byte GetByte(int ordinal) => throw new NotSupportedException();
        public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
            => throw new NotSupportedException();
        public override char GetChar(int ordinal) => throw new NotSupportedException();
        public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
            => throw new NotSupportedException();
        public override DateTime GetDateTime(int ordinal) => throw new NotSupportedException();
        public override decimal GetDecimal(int ordinal) => throw new NotSupportedException();
        public override double GetDouble(int ordinal) => throw new NotSupportedException();
        public override float GetFloat(int ordinal) => throw new NotSupportedException();
        public override Guid GetGuid(int ordinal) => throw new NotSupportedException();
        public override short GetInt16(int ordinal) => throw new NotSupportedException();
        public override int GetInt32(int ordinal) => throw new NotSupportedException();
        public override long GetInt64(int ordinal) => throw new NotSupportedException();
        public override string GetString(int ordinal) => throw new NotSupportedException();
    }
}
