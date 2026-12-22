using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace PostgresqlTests;

/// <summary>
/// GH-6806. With Npgsql's NodaTime plugin in play (Marten's <c>UseNodaTime()</c> turns it on for the whole
/// process), a <c>timestamptz</c> read with <c>ExecuteScalar</c> comes back as <c>NodaTime.Instant</c>, and
/// <c>PersistedCounts.OldestOutgoing</c> was always null: the stuck-outbox signal stood down as "not measured"
/// forever. The plugin goes on this one data source here rather than Npgsql's global type mapper, so the rest
/// of the suite's process is left alone.
/// </summary>
public class oldest_outgoing_with_nodatime_6806 : IAsyncLifetime
{
    private NpgsqlDataSource _dataSource = null!;
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = new NpgsqlDataSourceBuilder(Servers.PostgresConnectionString);
        builder.UseNodaTime();
        _dataSource = builder.Build();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.OutboxStaleTime = 5.Minutes();
                opts.PersistMessagesWithPostgresql(_dataSource, "oldest_outgoing_6806");
            }).StartAsync();

        await _host.RebuildAllEnvelopeStorageAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        await _dataSource.DisposeAsync();
    }

    [Fact]
    public async Task the_data_source_really_reads_timestamptz_as_a_nodatime_instant()
    {
        // The premise of the test: without it, the assertions below prove nothing
        await using var cmd = _dataSource.CreateCommand("select now()");
        var raw = await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
        raw.ShouldBeOfType<NodaTime.Instant>();
    }

    [Fact]
    public async Task reports_the_head_of_the_outbox()
    {
        var store = _host.GetRuntime().Storage;

        (await store.Admin.FetchCountsAsync()).OldestOutgoing
            .ShouldBeNull("an empty outbox has no head");

        var before = DateTimeOffset.UtcNow.Subtract(5.Seconds());
        await store.Outbox.StoreOutgoingAsync(ObjectMother.Envelope(), 0);
        var after = DateTimeOffset.UtcNow.Add(5.Seconds());

        var counts = await store.Admin.FetchCountsAsync();
        counts.Outgoing.ShouldBe(1);

        var head = counts.OldestOutgoing.ShouldNotBeNull();
        head.Offset.ShouldBe(TimeSpan.Zero);
        head.ShouldBeGreaterThan(before);
        head.ShouldBeLessThan(after);
    }
}
