using IntegrationTests;
using JasperFx.Core;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Core;
using Weasel.Core.Migrations;
using Weasel.SqlServer;
using Wolverine;
using Wolverine.Persistence.Durability;
using Wolverine.SqlServer;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace SqlServerTests.Persistence;

/// <summary>
/// GH-6215. The outbox recovery's claim lives in the uspDiscardAndReassignOutgoing stored procedure, which now claims
/// only the rows that are still unowned. Its name and parameters are unchanged; only the body is new. A database that
/// already has the old, unconditional body (every 6.x database, and every 7.0 one before this change) gets the new body
/// from the message store's startup migration: Weasel compares the procedure's text in sys.sql_modules with the body
/// Wolverine declares and applies CREATE OR ALTER PROCEDURE when they differ
/// </summary>
[Collection("sqlserver")]
public class Bug_6215_claim_procedure_is_upgraded : IAsyncLifetime
{
    private const string SchemaName = "claim_proc_6215";

    // The body every release before GH-6215 created
    private const string OldBody = $"""
                                    CREATE OR ALTER PROCEDURE {SchemaName}.uspDiscardAndReassignOutgoing
                                        @discards {SchemaName}.EnvelopeIdList READONLY,
                                        @reassigned {SchemaName}.EnvelopeIdList READONLY,
                                        @ownerId INT

                                    AS

                                    DELETE
                                    FROM {SchemaName}.wolverine_outgoing_envelopes
                                    WHERE id IN (SELECT id FROM @discards);

                                    UPDATE {SchemaName}.wolverine_outgoing_envelopes
                                    SET owner_id = @ownerId
                                    WHERE id IN (SELECT id FROM @reassigned);
                                    """;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(Token);
        await conn.DropSchemaAsync(SchemaName, Token);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private static Task<IHost> startAsync()
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ClaimProcedure6215";
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 1.Hours();
                opts.Durability.ScheduledJobPollingTime = 1.Hours();

                // The default AutoBuildMessageStorageOnStartup, CreateOrUpdate
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, SchemaName);
            }).StartAsync(Token);
    }

    private static async Task<string> procedureBodyAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(Token);

        var cmd = conn.CreateCommand();
        cmd.CommandText = """
                          select m.definition from sys.sql_modules m
                          inner join sys.objects o on m.object_id = o.object_id
                          inner join sys.schemas s on o.schema_id = s.schema_id
                          where o.name = 'uspDiscardAndReassignOutgoing' and s.name = @schema
                          """;
        cmd.Parameters.AddWithValue("@schema", SchemaName);

        return (string)(await cmd.ExecuteScalarAsync(Token))!;
    }

    private static async Task installTheOldBodyAsync()
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(Token);

        var cmd = conn.CreateCommand();
        cmd.CommandText = OldBody;
        await cmd.ExecuteNonQueryAsync(Token);
    }

    private static Envelope outgoing(int ownerId)
    {
        return new Envelope
        {
            Id = Guid.NewGuid(),
            Destination = new Uri("stub://claim-6215"),
            Status = EnvelopeStatus.Outgoing,
            OwnerId = ownerId,
            MessageType = "claim-6215",
            ContentType = "application/json",
            Data = "{}"u8.ToArray(),
            SentAt = DateTimeOffset.UtcNow
        };
    }

    private static async Task<int> ownerOfAsync(IMessageStore store, Envelope envelope)
    {
        var rows = await store.Admin.AllOutgoingAsync();
        return rows.Single(x => x.Id == envelope.Id).OwnerId;
    }

    [Fact]
    public async Task a_database_with_the_old_procedure_gets_the_conditional_claim_on_startup()
    {
        // A store as an earlier release left it: everything in place, with the old body of the procedure
        using (var first = await startAsync())
        {
            await installTheOldBodyAsync();
            (await procedureBodyAsync()).ShouldNotContain("owner_id = 0");

            // The old body takes a row another node owns
            var store = first.GetRuntime().Storage;
            var owned = outgoing(5);
            await store.Outbox.StoreOutgoingAsync(owned, 5);
            await store.Outbox.DiscardAndReassignOutgoingAsync([], [owned], 7);
            (await ownerOfAsync(store, owned)).ShouldBe(7);

            // ...and the store sees that its procedure differs from what it declares
            var database = (IDatabase)store;
            await Should.ThrowAsync<DatabaseValidationException>(() =>
                database.AssertDatabaseMatchesConfigurationAsync(Token));

            await first.StopAsync(Token);
        }

        // The next node to start migrates the store and puts the new body in place
        using var second = await startAsync();

        var body = await procedureBodyAsync();
        body.ShouldContain("(@ownerId = 0 OR owner_id = 0)");

        var upgraded = second.GetRuntime().Storage;
        await ((IDatabase)upgraded).AssertDatabaseMatchesConfigurationAsync(Token);

        // A node claims only what is still unowned...
        var ownedElsewhere = outgoing(5);
        var unowned = outgoing(TransportConstants.AnyNode);
        await upgraded.Outbox.StoreOutgoingAsync(ownedElsewhere, 5);
        await upgraded.Outbox.StoreOutgoingAsync(unowned, TransportConstants.AnyNode);

        await upgraded.Outbox.DiscardAndReassignOutgoingAsync([], [ownedElsewhere, unowned], 7);
        (await ownerOfAsync(upgraded, ownedElsewhere)).ShouldBe(5);
        (await ownerOfAsync(upgraded, unowned)).ShouldBe(7);

        // ...and releasing rows back to any node still takes them from their owner
        await upgraded.Outbox.DiscardAndReassignOutgoingAsync([], [ownedElsewhere], TransportConstants.AnyNode);
        (await ownerOfAsync(upgraded, ownedElsewhere)).ShouldBe(TransportConstants.AnyNode);

        await second.StopAsync(Token);
    }
}
