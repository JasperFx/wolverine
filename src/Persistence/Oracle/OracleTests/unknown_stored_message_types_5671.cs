using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Oracle;

namespace OracleTests;

// GH-5671
[Collection("oracle")]
public class unknown_stored_message_types_on_oracle : UnknownStoredMessageTypesCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithOracle(Servers.OracleConnectionString, "WOLVERINE");
    }
}
