using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ComplianceTests.ErrorHandling.Faults;
using Wolverine.ErrorHandling;
using Wolverine.RDBMS;
using Wolverine.Sqlite;
using Wolverine.Util;

namespace SqliteTests;

/// <summary>
/// GH-5554 on SQLite: a Fault&lt;T&gt; for a durable destination is written in the dead letter's transaction.
/// See <see cref="DurableFaultPublishingCompliance" />
/// </summary>
[Collection("sqlite")]
public class SqliteFaultPublishingTests : DurableFaultPublishingCompliance, IDisposable
{
    private readonly SqliteTestDatabase _database = Servers.CreateDatabase(nameof(SqliteFaultPublishingTests));

    public void Dispose() => _database.Dispose();

    public override async Task<IHost> BuildCleanHostAsync(Action<WolverineOptions>? optionalCompose = null)
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.PersistMessagesWithSqlite(_database.ConnectionString);
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);

                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.KeepAfterMessageHandling = 5.Minutes();

                opts.Discovery.IncludeType<AlwaysFailsHandler>();
                opts.Discovery.IncludeType<FaultSinkHandler>();
                opts.Services.AddSingleton<FaultSink>();

                opts.OnException<Exception>().MoveToErrorQueue();
                opts.PublishFaultEvents();
                opts.Policies.UseDurableLocalQueues();

                optionalCompose?.Invoke(opts);
            }).StartAsync();
    }

    protected override async Task<DurableSnapshot> SnapshotAsync(IHost host)
    {
        await using var conn = new SqliteConnection(_database.ConnectionString);
        await conn.OpenAsync();

        var deadLetters = await scalarAsync(conn, $"SELECT COUNT(*) FROM {DatabaseConstants.DeadLetterTable}", null);

        // In the inbox for a durable local queue, in the outbox for a remote durable destination
        var faults = await scalarAsync(conn,
            $"SELECT (SELECT COUNT(*) FROM {DatabaseConstants.OutgoingTable} WHERE {DatabaseConstants.MessageType} = @type)" +
            $" + (SELECT COUNT(*) FROM {DatabaseConstants.IncomingTable} WHERE {DatabaseConstants.MessageType} = @type)",
            typeof(Fault<OrderPlaced>).ToMessageTypeName());

        return new DurableSnapshot(deadLetters, faults);
    }

    private static async Task<int> scalarAsync(SqliteConnection conn, string sql, string? messageType)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        if (messageType != null) cmd.Parameters.AddWithValue("@type", messageType);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }
}
