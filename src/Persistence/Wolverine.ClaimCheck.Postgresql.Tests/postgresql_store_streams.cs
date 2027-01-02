using CoreTests.Persistence.ClaimCheck;
using IntegrationTests;
using Npgsql;
using Shouldly;
using Wolverine.Persistence;

namespace Wolverine.ClaimCheck.Postgresql.Tests;

public class postgresql_store_streams : StreamingClaimCheckStoreCompliance, IAsyncLifetime
{
    private readonly string _schema = "claim_check_stream_" + Guid.NewGuid().ToString("N")[..12];
    private NpgsqlDataSource _dataSource = null!;
    private PostgresqlClaimCheckStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _dataSource = NpgsqlDataSource.Create(Servers.PostgresConnectionString);
        _store = new PostgresqlClaimCheckStore(_dataSource, _schema);
        await _store.DeleteAsync(new ClaimCheckToken("warmup", "text/plain", 0));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await executeAsync($"drop schema if exists \"{_schema}\" cascade");
        }
        catch
        {
            // best-effort cleanup
        }
        finally
        {
            await _dataSource.DisposeAsync();
        }
    }

    protected override IStreamingClaimCheckStore theStore => _store;

    protected override async Task<int> countPayloadsAsync()
        => (int)(long)(await executeAsync($"select count(*) from \"{_schema}\".\"wolverine_claim_check\""))!;

    private async Task<object?> executeAsync(string sql)
    {
        await using var conn = await _dataSource.OpenConnectionAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    /// <summary>
    /// A pool of one connection, which a read that kept its own would leave empty.
    /// </summary>
    private static NpgsqlDataSource oneConnection()
        => NpgsqlDataSource.Create(new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString)
        {
            MaxPoolSize = 1,
            Timeout = 5
        }.ConnectionString);

    private static ValueTask disposeAsync(Stream stream, bool asynchronously)
    {
        if (asynchronously)
        {
            return stream.DisposeAsync();
        }

#pragma warning disable VSTHRD103 // The synchronous one is what this is about
        stream.Dispose();
#pragma warning restore VSTHRD103
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task a_disposed_read_gives_its_connection_back(bool asynchronously)
    {
        await using var dataSource = oneConnection();
        var store = new PostgresqlClaimCheckStore(dataSource, _schema);
        var token = await store.StoreAsync(new ForwardOnlyStream(new byte[500_000]), "application/pdf",
            TestContext.Current.CancellationToken);

        var stream = await store.OpenReadAsync(token, TestContext.Current.CancellationToken);
        await stream.ReadExactlyAsync(new byte[5_000], TestContext.Current.CancellationToken);

        await disposeAsync(stream, asynchronously);

        (await store.LoadAsync(token, TestContext.Current.CancellationToken)).Length.ShouldBe(500_000);
    }

    [Fact]
    public async Task a_read_that_finds_nothing_gives_its_connection_back()
    {
        await using var dataSource = oneConnection();
        var store = new PostgresqlClaimCheckStore(dataSource, _schema);
        var missing = new ClaimCheckToken("missing", "application/pdf", 1);

        for (var i = 0; i < 3; i++)
        {
            await Should.ThrowAsync<KeyNotFoundException>(() =>
                store.OpenReadAsync(missing, TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public async Task the_length_of_a_stream_is_kept_in_the_table_as_one_of_bytes_is()
    {
        await _store.StoreAsync(new ForwardOnlyStream(new byte[12_345]), "application/pdf",
            TestContext.Current.CancellationToken);

        (await executeAsync($"select length from \"{_schema}\".\"wolverine_claim_check\"")).ShouldBe(12_345L);
    }
}
