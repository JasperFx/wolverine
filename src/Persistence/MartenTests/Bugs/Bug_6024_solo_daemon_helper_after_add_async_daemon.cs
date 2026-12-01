using IntegrationTests;
using JasperFx.Core;
using JasperFx.Events.Daemon;
using JasperFx.Events.Projections;
using JasperFx.Resources;
using Marten;
using Marten.Events;
using Marten.Events.Aggregation;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Marten;

namespace MartenTests.Bugs;

/// <summary>
/// GH-6024. The TestSupport fixture <c>write-specs --store marten</c> generates calls
/// <c>services.MartenDaemonModeIsSolo()</c> on top of an application that already runs <c>AddAsyncDaemon(...)</c>.
/// Before marten#6201 (Marten 10.0.0-rc.4) that swapped in a projection coordinator nobody started, so no daemon ran
/// and every read-model step timed out. This is the fixture's shape: the async projection has to catch up.
/// </summary>
public class Bug_6024_solo_daemon_helper_after_add_async_daemon : IAsyncLifetime
{
    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery();
                opts.Durability.Mode = DurabilityMode.Solo;

                // The application's own registration
                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "bug_6024";
                        m.Projections.Add<Bug6024TallyProjection>(ProjectionLifecycle.Async);
                    })
                    .AddAsyncDaemon(DaemonMode.HotCold)
                    .IntegrateWithWolverine();

                opts.Services.AddResourceSetupOnStartup();
            })
            // What the generated TestSupport fixture adds in its ConfigureServices
            .ConfigureServices(services => services.MartenDaemonModeIsSolo())
            .StartAsync();

        await theHost.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task the_async_daemon_runs_and_catches_up()
    {
        var store = theHost.DocumentStore();
        var id = Guid.NewGuid();

        await using (var session = store.LightweightSession())
        {
            session.Events.StartStream(id, new Bug6024Counted(), new Bug6024Counted());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await theHost.WaitForNonStaleProjectionDataAsync(30.Seconds());

        await using var query = store.QuerySession();
        var tally = await query.LoadAsync<Bug6024Tally>(id, TestContext.Current.CancellationToken);
        tally.ShouldNotBeNull().Count.ShouldBe(2);
    }
}

public record Bug6024Counted;

public class Bug6024Tally
{
    public Guid Id { get; set; }
    public int Count { get; set; }
}

public class Bug6024TallyProjection : SingleStreamProjection<Bug6024Tally, Guid>
{
    public void Apply(Bug6024Tally tally, Bug6024Counted _) => tally.Count++;
}
