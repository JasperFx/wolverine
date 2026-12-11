using System.Collections.Concurrent;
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
using Wolverine.RDBMS;
using Wolverine.Tracking;
using Xunit;

namespace PostgresqlTests.Bugs;

public record Gh6435Work(Guid Id);

public static class Gh6435WorkHandler
{
    public static readonly ConcurrentDictionary<Guid, Guid> Started = new();
    private static readonly ConcurrentDictionary<Guid, TaskCompletionSource> _gates = new();

    public static TaskCompletionSource GateFor(Guid id) =>
        _gates.GetOrAdd(id, _ => new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));

    public static Task Handle(Gh6435Work message, Envelope envelope)
    {
        Started[message.Id] = envelope.Id;
        return GateFor(message.Id).Task;
    }
}

/// <summary>
/// GH-6435, found by the durable compliance rig's <c>a_handler_outliving_the_drain_is_not_released_before_the_process_exits</c>.
/// A drain that times out holds the rows of the handlers still running (GH-4797), but graceful shutdown then released
/// everything the node owned -- <c>ReleaseAllOwnershipAsync</c>, and again with the node record -- while those handlers
/// were still running, so another node could claim and run the same message before the process exited.
/// </summary>
public class Bug_6435_shutdown_holds_rows_still_running : PostgresqlContext, IAsyncLifetime
{
    private const string SchemaName = "gh6435";
    private readonly string _queueName = $"gh6435{Guid.NewGuid():N}";
    private IHost _host = null!;
    private int _node;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6435WorkHandler));
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.DrainTimeout = 1.Seconds();
                opts.DefaultExecutionTimeout = 5.Minutes();

                opts.PublishMessage<Gh6435Work>().ToLocalQueue(_queueName);
                opts.LocalQueue(_queueName).MaximumParallelMessages(1).UseDurableInbox();

                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync(TestContext.Current.CancellationToken);

        _node = _host.GetRuntime().DurabilitySettings.AssignedNodeNumber;
    }

    public ValueTask DisposeAsync()
    {
        foreach (var id in Gh6435WorkHandler.Started.Keys) Gh6435WorkHandler.GateFor(id).TrySetResult();
        _host.Dispose();
        return ValueTask.CompletedTask;
    }

    private async Task<List<(Guid Id, string Status, int Owner)>> rowsAtAsync(string address)
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            $"select id, status, owner_id from {SchemaName}.{DatabaseConstants.IncomingTable} where received_at = @address",
            conn);
        cmd.Parameters.AddWithValue("address", address);

        var rows = new List<(Guid, string, int)>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) rows.Add((reader.GetGuid(0), reader.GetString(1), reader.GetInt32(2)));
        return rows;
    }

    private static async Task waitForAsync(Func<Task<bool>> condition, string message)
    {
        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition()) return;
            await Task.Delay(100.Milliseconds());
        }

        (await condition()).ShouldBeTrue(message);
    }

    [Fact]
    public async Task a_handler_still_running_at_shutdown_keeps_its_row_out_of_the_release()
    {
        var address = $"local://{_queueName}/";

        // One slot: the first message runs and never finishes, the other two wait behind it
        var ids = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var bus = _host.MessageBus();
        foreach (var id in ids) await bus.PublishAsync(new Gh6435Work(id));

        await waitForAsync(async () => Gh6435WorkHandler.Started.Count(x => ids.Contains(x.Key)) == 1
                                       && (await rowsAtAsync(address)).Count == 3,
            "One message never started with all three stored");

        var running = Gh6435WorkHandler.Started.Single(x => ids.Contains(x.Key)).Value;

        await _host.StopAsync(TestContext.Current.CancellationToken);

        var rows = await rowsAtAsync(address);

        // The running handler's row was never handed to another node: still Incoming, held by this node, negated
        var row = rows.Single(x => x.Id == running);
        row.Status.ShouldBe("Incoming");
        row.Owner.ShouldBe(-_node, "The row of a handler still running was released by the shutdown");

        // Everything else is released as before
        foreach (var other in rows.Where(x => x.Id != running))
        {
            other.Owner.ShouldBe(0);
        }
    }

    [Fact]
    public async Task a_shutdown_with_nothing_still_running_releases_everything_this_node_owns()
    {
        // Rows this node owns that nothing is running, at an address no receiver serves
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync(TestContext.Current.CancellationToken);
            for (var i = 0; i < 2; i++)
            {
                await using var cmd = new NpgsqlCommand(
                    $"insert into {SchemaName}.{DatabaseConstants.IncomingTable} (id, status, owner_id, body, message_type, received_at) values (@id, 'Incoming', @owner, @body, 'test', 'local://gh6435-elsewhere')",
                    conn);
                cmd.Parameters.AddWithValue("id", Guid.NewGuid());
                cmd.Parameters.AddWithValue("owner", _node);
                cmd.Parameters.AddWithValue("body", new byte[] { 1, 2, 3 });
                await cmd.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
            }
        }

        await _host.StopAsync(TestContext.Current.CancellationToken);

        (await rowsAtAsync("local://gh6435-elsewhere")).ShouldAllBe(x => x.Owner == 0);
    }
}
