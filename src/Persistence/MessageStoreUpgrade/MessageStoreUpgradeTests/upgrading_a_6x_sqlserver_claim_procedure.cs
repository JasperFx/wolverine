using Shouldly;
using Xunit;

namespace MessageStoreUpgrade;

/// <summary>
/// GH-6215. What only SQL Server has: the outbox recovery claims its rows through the uspDiscardAndReassignOutgoing
/// stored procedure. 7.0 keeps its name and parameters and changes its body, so a node claims only the rows that are
/// still unowned. Procedures are not in <see cref="SchemaSnapshot" />, which compares tables, so this reads the body
/// from sys.sql_modules
/// </summary>
public class upgrading_a_6x_sqlserver_claim_procedure() : UpgradeTestContext(new SqlServerUpgradeStore())
{
    private const string ConditionalClaim = "(@ownerId = 0 OR owner_id = 0)";

    private async Task<string> claimProcedureAsync()
    {
        await using var conn = Store.OpenConnection();
        await conn.OpenAsync(Token);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "select m.definition from sys.sql_modules m " +
                          "inner join sys.objects o on m.object_id = o.object_id " +
                          "inner join sys.schemas s on o.schema_id = s.schema_id " +
                          $"where o.name = 'uspDiscardAndReassignOutgoing' and s.name = '{Store.Schema}'";

        return (string)(await cmd.ExecuteScalarAsync(Token))!;
    }

    [Fact]
    public async Task the_7_0_migration_makes_the_outbox_claim_conditional()
    {
        await seedWith6xAsync();
        (await claimProcedureAsync()).ShouldNotContain(ConditionalClaim);

        await stopAsync(await start7xAsync());
        (await claimProcedureAsync()).ShouldContain(ConditionalClaim);
    }

    [Fact]
    public async Task a_6_67_1_node_that_migrates_on_startup_puts_its_own_claim_back_until_the_next_7_0_node()
    {
        // The procedure is not a table, so GH-6137's add-only migrations do not cover it: a 6.x node that migrates the
        // store on startup writes its own, unconditional body back. Both bodies take the same parameters, so every
        // node keeps working, and the next 7.0 node to start makes the claim conditional again
        await seedWith6xAsync();
        await stopAsync(await start7xAsync());

        await Wolverine6Seeder.RestartOnAsync(Wolverine6Seeder.AddOnlyRelease, Store.Name, Store.ConnectionString,
            Store.Schema, OutboundPort);
        (await claimProcedureAsync()).ShouldNotContain(ConditionalClaim);

        await start7xAsync();
        (await claimProcedureAsync()).ShouldContain(ConditionalClaim);
    }
}
