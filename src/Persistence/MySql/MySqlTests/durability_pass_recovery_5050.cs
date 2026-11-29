using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.MySql;

namespace MySqlTests;

/// <summary>
/// GH-5050 on MySQL. See <see cref="DurabilityPassRecoveryCompliance" />
/// </summary>
[Collection("mysql")]
public class durability_pass_recovery_5050 : DurabilityPassRecoveryCompliance
{
    protected override string SchemaName => "gh5050_pass_mysql";

    protected override void ConfigurePersistence(WolverineOptions opts, string schemaName)
    {
        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, schemaName);
    }

    protected override string Quote(string column) => $"`{column}`";
}
