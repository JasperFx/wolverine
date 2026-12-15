using IntegrationTests;
using JasperFx.Events.Projections;
using Marten;
using MartenTests.Distribution.TripDomain;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Configuration.EventModeling.Scaffolding;
using Wolverine.Marten;
using Wolverine.Marten.Distribution;

namespace MartenTests.Bugs;

// GH-6605: under UseWolverineManagedEventSubscriptionDistribution, Wolverine's coordinator was Marten's
// IProjectionCoordinator only, never JasperFx's, so a store-agnostic caller (Bobcat's ResetAsync) paused nothing. And
// MartenDaemonModeIsSolo() -- which the scaffolded TestSupport added -- registered Marten's ExplicitProjectionCoordinator
// over Wolverine's without changing the daemon mode, so the GH-3388 check never saw it.
public class Bug_6605_managed_distribution_coordinator_registration : PostgresqlContext
{
    private static IHostBuilder configureHost(bool managed, bool soloHelperAfter = false, bool soloHelperBefore = false)
    {
        var builder = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                if (soloHelperBefore) opts.Services.MartenDaemonModeIsSolo();

                opts.Services.AddMarten(m =>
                    {
                        m.DisableNpgsqlLogging = true;
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "bug6605";
                        m.Projections.Add<TripProjection>(ProjectionLifecycle.Async);
                    })
                    .IntegrateWithWolverine(m => m.UseWolverineManagedEventSubscriptionDistribution = managed);
            });

        // Where a test fixture adds it: after the application's own registrations
        return soloHelperAfter ? builder.ConfigureServices(services => services.MartenDaemonModeIsSolo()) : builder;
    }

    [Fact]
    public void the_jasperfx_coordinator_resolves_to_the_one_wolverine_coordinator()
    {
        using var host = configureHost(managed: true).Build();

        var wolverine = host.Services.GetRequiredService<WolverineProjectionCoordinator>();
        host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>().ShouldBeSameAs(wolverine);
        host.Services.GetRequiredService<JasperFx.Events.Daemon.IProjectionCoordinator>().ShouldBeSameAs(wolverine);
        host.Services.GetServices<JasperFx.Events.Daemon.IProjectionCoordinator>().ShouldHaveSingleItem().ShouldBeSameAs(wolverine);
    }

    [Fact]
    public async Task marten_daemon_mode_is_solo_after_the_integration_is_refused()
    {
        using var host = configureHost(managed: true, soloHelperAfter: true).Build();

        var ex = await Should.ThrowAsync<InvalidOperationException>(() => host.StartAsync());

        ex.Message.ShouldContain("UseWolverineManagedEventSubscriptionDistribution");
        ex.Message.ShouldContain("MartenDaemonModeIsSolo()");
        ex.Message.ShouldContain("ExplicitProjectionCoordinator");
        ex.Message.ShouldContain("services.RunWolverineInSoloMode()");
    }

    [Fact]
    public async Task marten_daemon_mode_is_solo_before_the_integration_leaves_wolverines_coordinator_in_charge()
    {
        // Wolverine's registrations come last, so they are the ones resolved, and nothing is refused
        using var host = configureHost(managed: true, soloHelperBefore: true).Build();

        var wolverine = host.Services.GetRequiredService<WolverineProjectionCoordinator>();
        host.Services.GetRequiredService<Marten.Events.Daemon.Coordination.IProjectionCoordinator>().ShouldBeSameAs(wolverine);
        host.Services.GetRequiredService<JasperFx.Events.Daemon.IProjectionCoordinator>().ShouldBeSameAs(wolverine);

        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task marten_daemon_mode_is_solo_is_fine_without_managed_distribution()
    {
        using var host = configureHost(managed: false, soloHelperAfter: true).Build();

        await host.StartAsync(TestContext.Current.CancellationToken);
        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public void the_scaffold_names_the_store_wolverine_when_wolverine_runs_its_projections()
    {
        using var managed = configureHost(managed: true).Build();
        ScaffoldCommand.StoreOf(managed.Services).ShouldBe("wolverine");

        using var plain = configureHost(managed: false).Build();
        ScaffoldCommand.StoreOf(plain.Services).ShouldBe("marten");
    }
}
