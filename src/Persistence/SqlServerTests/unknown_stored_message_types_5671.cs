using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.SqlServer;

namespace SqlServerTests;

// GH-5671
[Collection("sqlserver")]
public class unknown_stored_message_types_on_sqlserver : UnknownStoredMessageTypesCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "unknown_types_5671");
    }
}
