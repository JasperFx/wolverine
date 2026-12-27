using IntegrationTests;
using JasperFx.Core;
using Wolverine.ComplianceTests.Compliance;
using Wolverine;
using Wolverine.Postgresql;

namespace PostgresqlTests;

public class LocalPostgresqlBackedFixture : TransportComplianceFixture, IAsyncLifetime
{
    public LocalPostgresqlBackedFixture() : base("local://one/durable".ToUri())
    {
    }

    public async ValueTask InitializeAsync()
    {
        await TheOnlyAppIs(opts =>
        {
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString);
            opts.Durability.Mode = DurabilityMode.Solo;
        });
    }

}

// One sender/receiver pair for the whole class, reset before each test (TransportCompliance.InitializeAsync), instead of
// a new pair for every test
[Collection("marten")]
public class LocalPostgresqlBackedTransportCompliance(LocalPostgresqlBackedFixture fixture)
    : TransportCompliance<LocalPostgresqlBackedFixture>(fixture), IClassFixture<LocalPostgresqlBackedFixture>;