using CoreTests.Persistence.ClaimCheck;
using IntegrationTests;
using Microsoft.Data.SqlClient;
using Shouldly;
using Wolverine.Persistence;

namespace Wolverine.ClaimCheck.SqlServer.Tests;

public class sql_server_store_streams : StreamingClaimCheckStoreCompliance, IAsyncLifetime
{
    private readonly string _schema = "claim_check_stream_" + Guid.NewGuid().ToString("N")[..12];
    private SqlServerClaimCheckStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = new SqlServerClaimCheckStore(Servers.SqlServerConnectionString, _schema);
        await _store.DeleteAsync(new ClaimCheckToken("warmup", "text/plain", 0));
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await executeAsync(
                $"drop table if exists [{_schema}].[wolverine_claim_check]; drop schema if exists [{_schema}];");
        }
        catch
        {
            // best-effort cleanup
        }
    }

    protected override IStreamingClaimCheckStore theStore => _store;

    protected override async Task<int> countPayloadsAsync()
        => (int)(await executeAsync($"select count(*) from [{_schema}].[wolverine_claim_check]"))!;

    private static async Task<object?> executeAsync(string sql)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return await cmd.ExecuteScalarAsync();
    }

    /// <summary>
    /// A pool of one connection, which a read that kept its own would leave empty.
    /// </summary>
    private SqlServerClaimCheckStore storeOnOneConnection()
        => new(new SqlConnectionStringBuilder(Servers.SqlServerConnectionString)
        {
            MaxPoolSize = 1,
            ConnectTimeout = 5,
            ApplicationName = _schema
        }.ConnectionString, _schema);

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
        var store = storeOnOneConnection();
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
        var store = storeOnOneConnection();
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

        (await executeAsync($"select length from [{_schema}].[wolverine_claim_check]")).ShouldBe(12_345L);
    }
}
