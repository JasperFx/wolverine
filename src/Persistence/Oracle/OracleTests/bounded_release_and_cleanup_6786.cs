using IntegrationTests;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Oracle.ManagedDataAccess.Client;
using Shouldly;
using Weasel.Core;
using Wolverine;
using Wolverine.Oracle;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace OracleTests;

/// <summary>
/// GH-6786. Oracle returned null from both bounded hooks, which means "cannot bound it": the orphan sweep released
/// everything a dead node owned in one UPDATE, and the cleanup deleted every expired handled row in one DELETE. Both
/// are bounded with ROWNUM now, and run the way their callers run them: on a plain connection, the cleanup with a
/// <c>now</c> parameter.
/// </summary>
[Collection("oracle")]
public class bounded_release_and_cleanup_6786 : IAsyncLifetime
{
    private const string SchemaName = "BOUNDED_6786";
    private const int DeadNode = 9_006;

    private IHost theHost = null!;
    private OracleMessageStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                // Nothing else may release or delete these rows while the statements are counted
                opts.Durability.OrphanedMessageSweepPollingTime = TimeSpan.FromHours(1);
                opts.Durability.ScheduledJobPollingTime = TimeSpan.FromHours(1);
                opts.Durability.HandledMessageCleanupPollingTime = TimeSpan.FromHours(1);
                opts.PersistMessagesWithOracle(Servers.OracleConnectionString, SchemaName);
            }).StartAsync();

        await theHost.RebuildAllEnvelopeStorageAsync();

        theStore = theHost.GetRuntime().Storage.As<OracleMessageStore>();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task one_release_statement_takes_at_most_the_batch_size_and_only_the_dead_nodes_rows()
    {
        var dead = Enumerable.Range(0, 5).Select(_ => incoming(DeadNode)).ToList();
        var live = incoming(DeadNode + 1);
        await theStore.StoreIncomingAsync([..dead, live]);

        var sql = theStore.BatchedReleaseOwnershipSql(theStore.DbObjectNameFor(DatabaseConstants.IncomingTable),
            DeadNode.ToString(), 2);
        sql.ShouldNotBeNull("null makes the sweep release every row of the node in one statement");

        (await executeAsync(sql)).ShouldBe(2);
        (await executeAsync(sql)).ShouldBe(2);
        (await executeAsync(sql)).ShouldBe(1);
        (await executeAsync(sql)).ShouldBe(0);

        var rows = await theStore.AllIncomingAsync();
        rows.Where(x => dead.Any(d => d.Id == x.Id)).ShouldAllBe(x => x.OwnerId == 0);
        rows.Single(x => x.Id == live.Id).OwnerId.ShouldBe(DeadNode + 1);
    }

    [Fact]
    public async Task one_cleanup_statement_deletes_at_most_the_batch_size_and_only_expired_handled_rows()
    {
        var expired = Enumerable.Range(0, 5).Select(_ => handled(DateTimeOffset.UtcNow.Subtract(1.Hours()))).ToList();
        var notYet = handled(DateTimeOffset.UtcNow.Add(1.Hours()));
        var stillIncoming = incoming(0);
        await theStore.StoreIncomingAsync([..expired, notYet, stillIncoming]);

        var sql = theStore.BatchedDeleteExpiredHandledEnvelopesSql(2);
        sql.ShouldNotBeNull("null makes the cleanup delete every expired row in one statement");

        (await executeAsync(sql, DateTimeOffset.UtcNow)).ShouldBe(2);
        (await executeAsync(sql, DateTimeOffset.UtcNow)).ShouldBe(2);
        (await executeAsync(sql, DateTimeOffset.UtcNow)).ShouldBe(1);
        (await executeAsync(sql, DateTimeOffset.UtcNow)).ShouldBe(0);

        var left = (await theStore.AllIncomingAsync()).Select(x => x.Id).OrderBy(x => x).ToList();
        left.ShouldBe(new[] { notYet.Id, stillIncoming.Id }.OrderBy(x => x).ToList());
    }

    private static Envelope incoming(int owner) => new()
    {
        Id = Guid.NewGuid(),
        Data = [1, 2, 3],
        MessageType = "bounded-6786",
        ContentType = EnvelopeConstants.JsonContentType,
        Destination = new Uri("local://bounded-6786"),
        Status = EnvelopeStatus.Incoming,
        OwnerId = owner
    };

    private static Envelope handled(DateTimeOffset keepUntil)
    {
        var envelope = incoming(0);
        envelope.Status = EnvelopeStatus.Handled;
        envelope.KeepUntil = keepUntil;
        return envelope;
    }

    // The way ReleaseOrphanedMessagesCommand and DeleteExpiredHandledEnvelopesCommand run them
    private async Task<int> executeAsync(string sql, DateTimeOffset? now = null)
    {
        await using var conn = await theStore.DataSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        var command = conn.CreateCommand(sql);
        if (now.HasValue) command.With("now", now.Value);
        return await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }
}
