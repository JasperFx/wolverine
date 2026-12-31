using System.Collections.Concurrent;
using Bobcat;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Postgresql;
using Wolverine.RabbitMQ;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Wolverine.Transports;
using Xunit;

namespace PostgresqlTests.Bugs;

public record Gh6431Work(Guid Id);

/// <summary>
/// The handler runs until the test lets it finish, so a drain always outlives DrainTimeout without a real long sleep
/// </summary>
public static class Gh6431WorkHandler
{
    public static readonly ConcurrentDictionary<Guid, int> Starts = new();
    public static readonly ConcurrentDictionary<Guid, int> Finishes = new();

    // Message id -> the id of the envelope, and so of the inbox row, that carried it
    public static readonly ConcurrentDictionary<Guid, Guid> Envelopes = new();
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> _gates = new();

    public static TaskCompletionSource GateFor(Guid id) =>
        _gates.GetOrAdd(id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public static async Task Handle(Gh6431Work message, Envelope envelope)
    {
        Envelopes[message.Id] = envelope.Id;
        Starts.AddOrUpdate(message.Id, 1, (_, count) => count + 1);
        await GateFor(message.Id).Task;
        Finishes.AddOrUpdate(message.Id, 1, (_, count) => count + 1);
    }
}

/// <summary>
/// GH-6431, reported with a careful analysis and a Testcontainers repro by matelb. A RabbitMQ listener with a durable
/// inbox and handlers that run for minutes: two run, two wait in the receiver. The inbox database has a short fault, the
/// listener pauses for inbox recovery, and the drain times out on the running handlers (GH-4797). The two that were only
/// waiting had never started, yet their rows stayed Incoming and owned by this live node -- where no recovery looks --
/// until the slowest running handler ended.
///
/// <para>The repro's 240 second handlers and killed backends are replaced by handlers that run until the test releases
/// them, a one second DrainTimeout, and the listener's own pause for inbox recovery (the call its receiver makes when an
/// inbox write fails). The database outage in the second test is the inbox table being renamed away and back.</para>
/// </summary>
public class Bug_6431_queued_rows_after_a_timed_out_drain : PostgresqlContext, IAsyncLifetime
{
    private const string SchemaName = "gh6431";
    private readonly string _queueName = $"gh6431-{Guid.NewGuid():N}";
    private IHost _host = null!;
    private Uri _listenerUri = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6431WorkHandler));
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                opts.Durability.Mode = DurabilityMode.Solo;

                // The drain gives up on the running handlers quickly, and recovery looks for released rows often
                opts.Durability.DrainTimeout = 1.Seconds();
                opts.Durability.ScheduledJobFirstExecution = 0.Seconds();
                opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();
                opts.DefaultExecutionTimeout = 5.Minutes();

                opts.UseRabbitMq().AutoProvision().AutoPurgeOnStartup();
                opts.PublishMessage<Gh6431Work>().ToRabbitQueue(_queueName);
                opts.ListenToRabbitQueue(_queueName).MaximumParallelMessages(2).UseDurableInbox();

                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync(TestContext.Current.CancellationToken);

        _listenerUri = _host.GetRuntime().Endpoints.ActiveListeners()
            .Single(x => x.Uri.ToString().Contains(_queueName)).Uri;
    }

    public async ValueTask DisposeAsync()
    {
        // Let anything still gated finish, so the host can stop
        foreach (var id in Gh6431WorkHandler.Starts.Keys) Gh6431WorkHandler.GateFor(id).TrySetResult();

        await renameInboxAsync(DatabaseConstants.IncomingTable + "_down", DatabaseConstants.IncomingTable, ifExists: true);
        await _host.StopAsync();
        _host.Dispose();
    }

    private static async Task renameInboxAsync(string from, string to, bool ifExists = false)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        var sql = $"alter table {(ifExists ? "if exists " : "")}{SchemaName}.{from} rename to {to}";
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Every inbox row at the listener's address, by envelope id
    /// </summary>
    private async Task<Dictionary<Guid, (string Status, int Owner)>> inboxRowsAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"select id, status, owner_id from {SchemaName}.{DatabaseConstants.IncomingTable} where received_at = @address", conn);
        cmd.Parameters.AddWithValue("address", _listenerUri.ToString());

        var rows = new Dictionary<Guid, (string, int)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows[reader.GetGuid(0)] = (reader.GetString(1), reader.GetInt32(2));
        return rows;
    }

    private static async Task<bool> waitForAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return true;
            await Task.Delay(100.Milliseconds());
        }

        return await condition();
    }

    private static bool started(Guid id) => Gh6431WorkHandler.Starts.ContainsKey(id);

    /// <summary>
    /// Four gated messages: two running, two waiting in the receiver with their rows stored in the inbox
    /// </summary>
    private async Task<(Guid[] Running, Guid[] Queued)> twoRunningAndTwoQueuedAsync()
    {
        var ids = Enumerable.Range(0, 4).Select(_ => Guid.NewGuid()).ToArray();
        var bus = _host.MessageBus();
        foreach (var id in ids) await bus.PublishAsync(new Gh6431Work(id));

        (await waitForAsync(async () => ids.Count(started) == 2 && (await inboxRowsAsync()).Count == 4, 30.Seconds()))
            .ShouldBeTrue("Two of the messages never started with all four stored in the inbox");

        // Settled: two slots, so the other two stay waiting
        await Task.Delay(500.Milliseconds());
        var running = ids.Where(started).ToArray();
        running.Length.ShouldBe(2);

        return (running, ids.Except(running).ToArray());
    }

    /// <summary>
    /// What the receiver does when an inbox write fails: the listener pauses for inbox recovery, which latches and
    /// drains the receiver, and InboxHealthRestarter restarts it once the database answers again
    /// </summary>
    private async Task theInboxHasAFaultAsync()
    {
        var agent = (ListeningAgent)_host.GetRuntime().Endpoints.FindListeningAgent(_listenerUri)!;
        await agent.PauseForInboxRecoveryAsync();
    }

    private async Task everythingFinishesExactlyOnceAsync(Guid[] ids)
    {
        foreach (var id in ids) Gh6431WorkHandler.GateFor(id).TrySetResult();

        (await waitForAsync(() => Task.FromResult(ids.All(Gh6431WorkHandler.Finishes.ContainsKey)), 30.Seconds()))
            .ShouldBeTrue("Not every message finished");

        // Long enough for a stray second copy to have been recovered and run
        (await SpecAssert.ContinuallyAsync(() => ids.All(id => Gh6431WorkHandler.Starts[id] == 1), 3.Seconds()))
            .ShouldBeTrue("every message stays started exactly once for 3.Seconds()");

        foreach (var id in ids)
        {
            Gh6431WorkHandler.Starts[id].ShouldBe(1, $"Message {id} ran more than once");
        }
    }

    [Fact]
    public async Task queued_envelopes_start_soon_after_a_timed_out_drain_while_the_running_ones_stay_held()
    {
        var (running, queued) = await twoRunningAndTwoQueuedAsync();

        await theInboxHasAFaultAsync();

        // Before GH-6431 these waited for the running handlers, which here never finish on their own
        (await waitForAsync(() => Task.FromResult(queued.All(started)), 30.Seconds()))
            .ShouldBeTrue("The queued messages never started while the running ones were still running");

        // GH-4797: the rows of the messages still running are still owned here, and not handed to anyone else
        var rows = await inboxRowsAsync();
        foreach (var id in running)
        {
            var row = rows[Gh6431WorkHandler.Envelopes[id]];
            row.Status.ShouldBe("Incoming");
            row.Owner.ShouldNotBe(TransportConstants.AnyNode);
        }

        await everythingFinishesExactlyOnceAsync(running.Concat(queued).ToArray());
    }

    [Fact]
    public async Task a_release_that_hits_the_database_still_down_lands_once_it_is_back()
    {
        var (running, queued) = await twoRunningAndTwoQueuedAsync();

        // The database is down for the drain's release: every statement against the inbox fails
        await renameInboxAsync(DatabaseConstants.IncomingTable, DatabaseConstants.IncomingTable + "_down");
        await theInboxHasAFaultAsync();

        // Well past the bounded attempts the release used to give up after
        (await SpecAssert.ContinuallyAsync(() => !queued.Any(started), 4.Seconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("queued.Any(started) stays false for 4.Seconds()");

        await renameInboxAsync(DatabaseConstants.IncomingTable + "_down", DatabaseConstants.IncomingTable);

        (await waitForAsync(() => Task.FromResult(queued.All(started)), 45.Seconds()))
            .ShouldBeTrue("The queued messages' rows stayed owned by this node after the database came back");

        running.Any(id => Gh6431WorkHandler.Finishes.ContainsKey(id)).ShouldBeFalse();

        await everythingFinishesExactlyOnceAsync(running.Concat(queued).ToArray());
    }

    /// <summary>
    /// GH-7105. This node was silent for so long that its peers took it for gone. They handed its rows back, and another
    /// node claimed them while they still waited here. A drain that gives up on a running handler releases what is waiting
    /// by id, and has to leave those alone: released, they run a second time while the other node is still at it
    /// </summary>
    [Fact]
    public async Task a_timed_out_drain_leaves_the_rows_another_node_claimed_meanwhile_alone()
    {
        var (running, queued) = await twoRunningAndTwoQueuedAsync();

        // In the node table, or the sweep for rows of departed nodes hands the rows back
        var runtime = _host.GetRuntime();
        var otherNode = await runtime.Storage.Nodes.PersistAsync(
            new WolverineNode { NodeId = Guid.NewGuid(), ControlUri = new Uri("stub://other-node"), LastHealthCheck = DateTimeOffset.UtcNow },
            TestContext.Current.CancellationToken);
        otherNode.ShouldNotBe(runtime.DurabilitySettings.AssignedNodeNumber);

        var runningRows = running.Select(id => Gh6431WorkHandler.Envelopes[id]).ToArray();
        var queuedRows = (await inboxRowsAsync()).Keys.Except(runningRows).ToArray();
        queuedRows.Length.ShouldBe(2);
        await claimForAsync(otherNode, queuedRows);

        await theInboxHasAFaultAsync();

        // Several recovery polls: a row that was released is claimed and started here
        (await SpecAssert.ContinuallyAsync(() => !queued.Any(started), 4.Seconds(), cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("A message another node had claimed ran here too");

        var rows = await inboxRowsAsync();
        foreach (var id in queuedRows) rows[id].ShouldBe(("Incoming", otherNode));
    }

    private static async Task claimForAsync(int node, Guid[] ids)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"update {SchemaName}.{DatabaseConstants.IncomingTable} set owner_id = @node where id = any(@ids)", conn);
        cmd.Parameters.AddWithValue("node", node);
        cmd.Parameters.AddWithValue("ids", ids);
        (await cmd.ExecuteNonQueryAsync()).ShouldBe(ids.Length);
    }
}
