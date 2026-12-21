using IntegrationTests;
using Marten;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Marten;

namespace MartenTests;

// Marten's message store is the PostgreSQL one, reached through IntegrateWithWolverine()
public class envelope_listing_on_marten : EnvelopeListingCompliance
{
    protected override void configureStorage(WolverineOptions opts)
    {
        opts.Services.AddMarten(m =>
        {
            m.Connection(Servers.PostgresConnectionString);
            m.DatabaseSchemaName = "envelope_listing_marten";
        }).IntegrateWithWolverine();
    }
}
