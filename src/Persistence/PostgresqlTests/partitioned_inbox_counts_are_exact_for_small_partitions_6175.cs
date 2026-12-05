using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace PostgresqlTests;

/// <summary>
/// GH-6175. With a partitioned inbox, FetchCountsAsync() read Incoming, Scheduled and Handled from each partition's
/// pg_class.reltuples estimate, and only fell back to an exact count when a partition had never been analyzed. Once
/// autoanalyze ran while messages were in flight, a small, quiet partition changed too few tuples to be analyzed again,
/// so it kept reporting messages long after they were handled and deleted. The GH-3885 rule for the outgoing and dead
/// letter tables now applies to the partitions too: an estimate below ExactCountThreshold is counted exactly.
/// </summary>
[Collection("marten")]
public class partitioned_inbox_counts_are_exact_for_small_partitions_6175 : IAsyncLifetime
{
    private const string SchemaName = "gh6175_counts";

    private IHost theHost = null!;
    private IMessageStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        // Fresh partitions for every test: one left with pages but no statistics by an earlier test would send every
        // count down the exact GROUP BY fallback and hide the stale estimate
        await executeAsync($"drop schema if exists {SchemaName} cascade");

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // An opt-in since GH-6176
                opts.Durability.EnableInboxPartitioning = true;

                // Nothing may claim or recover the rows this test writes behind Wolverine's back while it runs
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
            })
            .StartAsync();

        await theHost.RebuildAllEnvelopeStorageAsync();

        theStore = theHost.GetRuntime().Storage;
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Theory]
    [InlineData("Incoming")]
    [InlineData("Scheduled")]
    [InlineData("Handled")]
    public async Task a_partition_drained_after_it_was_analyzed_counts_as_empty(string status)
    {
        var partition = $"{SchemaName}.{DatabaseConstants.IncomingTable}_{status.ToLowerInvariant()}";

        // As autoanalyze would, but deterministically: no autovacuum to tidy up behind the test
        await executeAsync($"alter table {partition} set (autovacuum_enabled = false)");

        // Statistics gathered while 500 messages are in flight...
        await insertAsync(status, 500);
        await executeAsync($"analyze {partition}");

        // ...then every one of them is handled and deleted. No vacuum, so the dead tuples keep their pages and the
        // estimate stays where the analyze left it
        await executeAsync($"delete from {SchemaName}.{DatabaseConstants.IncomingTable}");

        var counts = await theStore.Admin.FetchCountsAsync();

        // Before GH-6175 this read about 500
        countOf(counts, status).ShouldBe(0);
    }

    [Fact]
    public async Task a_partly_drained_partition_counts_what_is_left()
    {
        var partition = $"{SchemaName}.{DatabaseConstants.IncomingTable}_incoming";
        await executeAsync($"alter table {partition} set (autovacuum_enabled = false)");

        await insertAsync("Incoming", 500);
        await executeAsync($"analyze {partition}");

        await executeAsync(
            $"delete from {partition} where ctid in (select ctid from {partition} limit 458)");

        var counts = await theStore.Admin.FetchCountsAsync();

        counts.Incoming.ShouldBe(42);
        counts.Scheduled.ShouldBe(0);
        counts.Handled.ShouldBe(0);
    }

    [Fact]
    public async Task zero_counts_on_an_empty_partitioned_inbox()
    {
        var counts = await theStore.Admin.FetchCountsAsync();

        counts.Incoming.ShouldBe(0);
        counts.Scheduled.ShouldBe(0);
        counts.Handled.ShouldBe(0);
    }

    private static int countOf(PersistedCounts counts, string status) => status switch
    {
        "Incoming" => counts.Incoming,
        "Scheduled" => counts.Scheduled,
        "Handled" => counts.Handled,
        _ => throw new ArgumentOutOfRangeException(nameof(status))
    };

    private static Task insertAsync(string status, int count)
    {
        return executeAsync(
            $"insert into {SchemaName}.{DatabaseConstants.IncomingTable} (id, status, owner_id, body, message_type, received_at) " +
            $"select gen_random_uuid(), '{status}', 0, decode(repeat('ab', 100), 'hex'), 'Some.Message', 'local://one/' " +
            $"from generate_series(1, {count})");
    }

    private static async Task executeAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        await conn.CloseAsync();
    }
}
