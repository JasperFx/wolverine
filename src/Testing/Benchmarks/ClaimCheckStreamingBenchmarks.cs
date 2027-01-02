using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using IntegrationTests;
using Microsoft.Data.SqlClient;
using Npgsql;
using Wolverine.ClaimCheck.Postgresql;
using Wolverine.ClaimCheck.SqlServer;
using Wolverine.Persistence;

namespace Benchmarks;

/// <summary>
/// What <see cref="IStreamingClaimCheckStore"/> saves over holding a payload in memory. The payload starts in a file
/// and ends nowhere, so what is measured is the trip into the store and the one out of it. Allocated is the column to
/// read: streamed, it should stay where it is as the payload grows.
///
/// <para>Each store is a class of its own, so a run can leave out what needs a server that is not there:
/// <c>dotnet run -c Release -f net10.0 --project src/Testing/Benchmarks -- --filter '*FileSystemClaimCheck*'</c></para>
/// <para><c>'*SqlServerClaimCheck*'</c> and <c>'*PostgresqlClaimCheck*'</c> use the servers of <see cref="Servers"/>,
/// so the docker-compose ones unless <c>ConnectionStrings__sqlserver</c> or <c>ConnectionStrings__postgres</c> says
/// otherwise.</para>
/// </summary>
[MemoryDiagnoser]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
[SimpleJob(warmupCount: 3, iterationCount: 10)]
public abstract class ClaimCheckStreamingBenchmarks
{
    private const string ContentType = "application/octet-stream";

    private string _source = null!;
    private IStreamingClaimCheckStore _store = null!;
    private ClaimCheckToken _stored = null!;

    [Params(100 * 1024, 1024 * 1024, 10 * 1024 * 1024)]
    public int Size;

    protected abstract Task<IStreamingClaimCheckStore> createStoreAsync();
    protected abstract Task removeStoreAsync();

    [GlobalSetup]
    public async Task Setup()
    {
        var content = new byte[Size];
        new Random(Size).NextBytes(content);

        _source = Path.Combine(Path.GetTempPath(), $"wolverine-bench-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(_source, content);

        _store = await createStoreAsync();
        _stored = await _store.StoreAsync(content, ContentType);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        File.Delete(_source);
        await removeStoreAsync();
    }

    // Each payload is deleted again in the operation that stored it, so that a store does not grow as it is measured

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Store")]
    public async Task StoreBytes()
    {
        var token = await _store.StoreAsync(await File.ReadAllBytesAsync(_source), ContentType);
        await _store.DeleteAsync(token);
    }

    [Benchmark]
    [BenchmarkCategory("Store")]
    public async Task StoreStream()
    {
        await using var source = new FileStream(_source, FileMode.Open, FileAccess.Read, FileShare.Read, 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var token = await _store.StoreAsync(source, ContentType);
        await _store.DeleteAsync(token);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Read")]
    public async Task LoadBytes()
    {
        var content = await _store.LoadAsync(_stored);
        await Stream.Null.WriteAsync(content);
    }

    [Benchmark]
    [BenchmarkCategory("Read")]
    public async Task OpenStream()
    {
        await using var content = await _store.OpenReadAsync(_stored);
        await content.CopyToAsync(Stream.Null);
    }
}

public class FileSystemClaimCheckBenchmarks : ClaimCheckStreamingBenchmarks
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), $"wolverine-bench-{Guid.NewGuid():N}");

    protected override Task<IStreamingClaimCheckStore> createStoreAsync()
        => Task.FromResult<IStreamingClaimCheckStore>(new FileSystemClaimCheckStore(_directory));

    protected override Task removeStoreAsync()
    {
        Directory.Delete(_directory, recursive: true);
        return Task.CompletedTask;
    }
}

/// <summary>
/// In a database of its own, made large enough to begin with: the files of a new one are a few megabytes and grow as
/// they fill, and the larger payloads would mostly measure that.
/// </summary>
public class SqlServerClaimCheckBenchmarks : ClaimCheckStreamingBenchmarks
{
    private readonly string _database = $"wolverine_bench_{Guid.NewGuid():N}";

    protected override async Task<IStreamingClaimCheckStore> createStoreAsync()
    {
        await executeAsync($"create database [{_database}]");
        await executeAsync(
            $"""
             alter database [{_database}] set recovery simple;
             alter database [{_database}] modify file (name = N'{_database}', size = 512MB);
             alter database [{_database}] modify file (name = N'{_database}_log', size = 512MB);
             """);

        var connectionString = new SqlConnectionStringBuilder(Servers.SqlServerConnectionString)
        {
            InitialCatalog = _database
        }.ConnectionString;

        return new SqlServerClaimCheckStore(connectionString);
    }

    protected override async Task removeStoreAsync()
    {
        SqlConnection.ClearAllPools();
        await executeAsync(
            $"alter database [{_database}] set single_user with rollback immediate; drop database [{_database}];");
    }

    private static async Task executeAsync(string sql)
    {
        await using var connection = new SqlConnection(Servers.SqlServerConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = 120;
        await command.ExecuteNonQueryAsync();
    }
}

public class PostgresqlClaimCheckBenchmarks : ClaimCheckStreamingBenchmarks
{
    private readonly string _schema = $"wv_bench_{Guid.NewGuid():N}";
    private NpgsqlDataSource _dataSource = null!;

    protected override Task<IStreamingClaimCheckStore> createStoreAsync()
    {
        _dataSource = NpgsqlDataSource.Create(Servers.PostgresConnectionString);
        return Task.FromResult<IStreamingClaimCheckStore>(new PostgresqlClaimCheckStore(_dataSource, _schema));
    }

    protected override async Task removeStoreAsync()
    {
        await using (var command = _dataSource.CreateCommand($"drop schema if exists \"{_schema}\" cascade"))
        {
            await command.ExecuteNonQueryAsync();
        }

        await _dataSource.DisposeAsync();
    }
}
