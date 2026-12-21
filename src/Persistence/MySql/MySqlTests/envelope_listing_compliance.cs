using IntegrationTests;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.MySql;

namespace MySqlTests;

[Collection("mysql")]
public class envelope_listing_on_mysql : EnvelopeListingCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.PersistMessagesWithMySql(Servers.MySqlConnectionString, "envelope_listing");
    }
}
