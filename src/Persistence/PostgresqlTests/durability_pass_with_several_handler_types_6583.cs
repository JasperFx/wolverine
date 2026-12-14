using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace PostgresqlTests;

/// <summary>
/// GH-6583, follow-ups to GH-6536. Under ServerlessWithOutbox a durability pass expands a message with several handler
/// types into one inbox row per handler type and runs each (proven on SQLite in GH-6536, here on PostgreSQL). The
/// expansion is visible to message tracking, so a tracked session around the pass completes, and the pass report counts
/// each handler type's run once, not the expanded original as well
/// </summary>
public class durability_pass_with_several_handler_types_6583 : IAsyncLifetime
{
    private const string SchemaName = "pass_several_handlers";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(PgPassSharedFirstHandler))
                    .IncludeType(typeof(PgPassSharedSecondHandler));
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, SchemaName);

                // A requeue leaves the row for a later pass
                opts.OnException<InvalidOperationException>().Requeue();
            }).StartAsync(Token);

        await theHost.RebuildAllEnvelopeStorageAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private static async Task<Dictionary<string, long>> inboxStatusesAsync()
    {
        await using var conn = new NpgsqlConnection(Servers.PostgresConnectionString);
        await conn.OpenAsync(Token);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select {DatabaseConstants.Status}, count(*) from {SchemaName}.{DatabaseConstants.IncomingTable} group by {DatabaseConstants.Status}";
        await using var reader = await cmd.ExecuteReaderAsync(Token);
        var counts = new Dictionary<string, long>();
        while (await reader.ReadAsync(Token)) counts[reader.GetString(0)] = reader.GetInt64(1);
        return counts;
    }

    [Fact]
    public async Task a_pass_runs_every_handler_type_of_a_published_message()
    {
        var id = Guid.NewGuid();
        await theHost.MessageBus().PublishAsync(new PgPassShared(id));

        var report = await theHost.RunDurabilityPassAsync(30.Seconds(), Token);

        report.FailedSteps.ShouldBe(0);
        PgPassSharedLog.Handled[id].OrderBy(x => x).ToArray().ShouldBe(["first", "second"]);
        (await inboxStatusesAsync()).Keys.ShouldNotContain(EnvelopeStatus.Incoming.ToString());

        // Two handler types ran. Before GH-6583 the expanded original was counted as well
        report.IncomingRecovered.ShouldBe(2);
    }

    [Fact]
    public async Task a_failing_handler_type_is_retried_by_itself()
    {
        var id = Guid.NewGuid();
        PgPassSharedLog.FailSecond[id] = true;
        await theHost.MessageBus().PublishAsync(new PgPassShared(id));

        await theHost.RunDurabilityPassAsync(30.Seconds(), Token);
        PgPassSharedLog.Handled[id].ToArray().ShouldBe(["first"]);

        PgPassSharedLog.FailSecond.TryRemove(id, out _);
        await theHost.RunDurabilityPassAsync(30.Seconds(), Token);

        PgPassSharedLog.Handled[id].ToArray().ShouldBe(["first", "second"]);
        (await inboxStatusesAsync()).Keys.ShouldNotContain(EnvelopeStatus.Incoming.ToString());
    }

    [Fact]
    public async Task a_tracked_session_around_the_pass_completes()
    {
        var id = Guid.NewGuid();

        // Before GH-6583 the session waited on the expanded original, which nothing ever finished, and timed out
        var session = await theHost.TrackActivity()
            .Timeout(15.Seconds())
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
            {
                await bus.PublishAsync(new PgPassShared(id));
                await theHost.RunDurabilityPassAsync(30.Seconds(), Token);
            }));

        PgPassSharedLog.Handled[id].OrderBy(x => x).ToArray().ShouldBe(["first", "second"]);
        // One per handler type
        session.Executed.MessagesOf<PgPassShared>().Count().ShouldBe(2);
    }
}

public record PgPassShared(Guid Id);

public static class PgPassSharedLog
{
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> Handled = new();
    public static readonly ConcurrentDictionary<Guid, bool> FailSecond = new();

    public static void Record(Guid id, string handler) => Handled.GetOrAdd(id, _ => new()).Enqueue(handler);
}

[WolverineIgnore]
public static class PgPassSharedFirstHandler
{
    public static void Handle(PgPassShared message) => PgPassSharedLog.Record(message.Id, "first");
}

[WolverineIgnore]
public static class PgPassSharedSecondHandler
{
    public static void Handle(PgPassShared message)
    {
        if (PgPassSharedLog.FailSecond.ContainsKey(message.Id))
        {
            throw new InvalidOperationException("Fails until told not to");
        }

        PgPassSharedLog.Record(message.Id, "second");
    }
}
