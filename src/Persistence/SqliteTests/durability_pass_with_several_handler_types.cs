using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Data.Sqlite;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.RDBMS;
using Wolverine.Sqlite;
using Wolverine.Tracking;

namespace SqliteTests;

/// <summary>
/// Under DurabilityMode.ServerlessWithOutbox a published message this application handles is written to the inbox
/// (GH-5046) and the next durability pass runs it (GH-5028). Since 7.0 a message type handled by two handler types has
/// one handler chain per handler type, and the pass has to run both of them, as two local queues would in the other
/// modes
/// </summary>
[Collection("sqlite")]
public class durability_pass_with_several_handler_types : IAsyncLifetime
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private readonly SqliteTestDatabase _database =
        Servers.CreateDatabase(nameof(durability_pass_with_several_handler_types));

    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(PassSharedFirstHandler))
                    .IncludeType(typeof(PassSharedSecondHandler));
                opts.PersistMessagesWithSqlite(_database.ConnectionString);

                // A requeue leaves the row for a later pass
                opts.OnException<InvalidOperationException>().Requeue();
            }).StartAsync();

        await theHost.RebuildAllEnvelopeStorageAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        _database.Dispose();
    }

    private async Task<Dictionary<string, long>> inboxStatusesAsync()
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync(Token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select {DatabaseConstants.Status}, count(*) from {DatabaseConstants.IncomingTable} group by {DatabaseConstants.Status}";
        await using var reader = await cmd.ExecuteReaderAsync(Token);
        var counts = new Dictionary<string, long>();
        while (await reader.ReadAsync(Token)) counts[reader.GetString(0)] = reader.GetInt64(1);
        return counts;
    }

    [Fact]
    public async Task a_pass_runs_every_handler_type_of_a_published_message()
    {
        var id = Guid.NewGuid();
        await theHost.MessageBus().PublishAsync(new PassShared(id));

        var report = await theHost.RunDurabilityPassAsync(30.Seconds(), Token);

        // 7.0.1: the row is executed through MultipleChainInvoker.ExecuteAsync, which throws
        // NoHandlerForEndpointException. Neither handler runs, and the row is left Incoming for every later pass
        report.FailedSteps.ShouldBe(0);
        PassSharedLog.Handled[id].OrderBy(x => x).ToArray().ShouldBe(["first", "second"]);
        (await inboxStatusesAsync()).Keys.ShouldNotContain(EnvelopeStatus.Incoming.ToString());
    }

    [Fact]
    public async Task a_failing_handler_type_is_retried_by_itself()
    {
        var id = Guid.NewGuid();
        PassSharedLog.FailSecond[id] = true;
        await theHost.MessageBus().PublishAsync(new PassShared(id));

        await theHost.RunDurabilityPassAsync(30.Seconds(), Token);
        PassSharedLog.Handled[id].ToArray().ShouldBe(["first"]);

        // The second handler type's row is left for a later pass, which does not run the first handler type again
        PassSharedLog.FailSecond.TryRemove(id, out _);
        await theHost.RunDurabilityPassAsync(30.Seconds(), Token);

        PassSharedLog.Handled[id].ToArray().ShouldBe(["first", "second"]);
        (await inboxStatusesAsync()).Keys.ShouldNotContain(EnvelopeStatus.Incoming.ToString());
    }
}

public record PassShared(Guid Id);

public static class PassSharedLog
{
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> Handled = new();
    public static readonly ConcurrentDictionary<Guid, bool> FailSecond = new();

    public static void Record(Guid id, string handler) => Handled.GetOrAdd(id, _ => new()).Enqueue(handler);
}

[WolverineIgnore]
public static class PassSharedFirstHandler
{
    public static void Handle(PassShared message) => PassSharedLog.Record(message.Id, "first");
}

[WolverineIgnore]
public static class PassSharedSecondHandler
{
    public static void Handle(PassShared message)
    {
        if (PassSharedLog.FailSecond.ContainsKey(message.Id)) throw new InvalidOperationException("Fails until told not to");
        PassSharedLog.Record(message.Id, "second");
    }
}
