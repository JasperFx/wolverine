using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.Persistence.Durability;
using Wolverine.SqlServer;
using Xunit;

namespace SqlServerTests;

/// <summary>
/// GH-6864. When the leader ejects a dead node, its inbox and outbox rows are released at ejection in the ancillary
/// store as well as the main database. The orphan sweep is slowed down past the end of the test, so it cannot do it.
/// </summary>
public class ejection_releases_every_database_6864 : IAsyncLifetime
{
    private IHost? _host;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    [Fact]
    public async Task a_dead_nodes_rows_are_released_in_the_ancillary_store_at_ejection()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                EjectedNodeReleaseScenario.ConfigureFastEjection(opts);

                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "eject6864");
                opts.PersistMessagesWithSqlServer(Servers.SqlServerConnectionString, "eject6864_anc",
                    MessageStoreRole.Ancillary);

                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
                opts.Discovery.DisableConventionalDiscovery();
            }).StartAsync(TestContext.Current.CancellationToken);

        // main database, ancillary store
        await EjectedNodeReleaseScenario.AssertEveryDatabaseIsReleasedAtEjectionAsync(_host, 2);
    }
}
