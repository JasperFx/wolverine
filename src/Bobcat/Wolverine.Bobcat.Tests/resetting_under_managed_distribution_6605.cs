using Bobcat;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Events;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Tracking;
using JasperFxCoordinator = JasperFx.Events.Daemon.IProjectionCoordinator;
using MartenCoordinator = Marten.Events.Daemon.Coordination.IProjectionCoordinator;

namespace Wolverine.Bobcat.Tests.ResettingUnderManagedDistribution;

// GH-6605: with UseWolverineManagedEventSubscriptionDistribution, Wolverine.Marten registered its coordinator only as
// Marten's IProjectionCoordinator, never as JasperFx's. Bobcat's ResetAsync pauses JasperFx's, found none, and truncated
// the store under running agents: the first reset logged ProgressionProgressOutOfOrderException and every later
// specification's async view ended in ProjectionCatchUpTimeoutException. Found in CritterStackSamples#61.

public record OpenTally(Guid Id);
public record CountTally(Guid Id);

public record TallyOpened;
public record TallyCounted;

public class Tally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public static Tally Create(TallyOpened e) => new();
    public void Apply(TallyCounted e) => Count++;
}

public static class TallyHandlers
{
    public static StartStream Handle(OpenTally command)
        => Storage.StartStream<Tally>(command.Id, new TallyOpened());

    public static void Handle(CountTally command, [WriteModel(nameof(CountTally.Id))] IEventStream<Tally> tally)
        => tally.AppendOne(new TallyCounted());
}

public abstract class ManagedDistributionHost : IAsyncLifetime
{
    protected abstract string Schema { get; }

    public IHost Host { get; private set; } = null!;

    protected virtual void Configure(IHostBuilder builder)
    {
    }

    // Whether the application itself runs Wolverine in Solo mode, rather than a test fixture overriding it
    protected virtual bool SoloInTheApplication => true;

    public Task<IHost> BuildAndStartAsync()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                if (SoloInTheApplication) opts.Durability.Mode = DurabilityMode.Solo;

                // The Solo loop re-drives every agent once a period; short, so a pause it undoes shows within the test
                opts.Durability.CheckAssignmentPeriod = 250.Milliseconds();

                opts.Policies.AutoApplyTransactions();
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(TallyHandlers));

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = Schema;
                        m.DisableNpgsqlLogging = true;
                        m.AutoCreateSchemaObjects = AutoCreate.All;
                        m.Projections.Snapshot<Tally>(SnapshotLifecycle.Async);
                    })
                    .IntegrateWithWolverine(x => x.UseWolverineManagedEventSubscriptionDistribution = true);
            });

        Configure(builder);

        return builder.StartAsync();
    }

    public async ValueTask InitializeAsync()
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await using var drop = new NpgsqlCommand($"drop schema if exists {Schema} cascade", conn);
            await drop.ExecuteNonQueryAsync();
        }

        Host = await BuildAndStartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (Host is null) return;
        await Host.StopAsync();
        Host.Dispose();
    }
}

public sealed class TallyHost : ManagedDistributionHost
{
    protected override string Schema => "bobcat_managed_reset";
}

// Every specification resets first, as the generated TestSupport's base class does
public class resetting_under_managed_distribution(TallyHost app)
    : WolverineSpec(app.Host), IClassFixture<TallyHost>, IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        ProjectionTimeout = 15.Seconds();
        await ResetAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public void the_jasperfx_coordinator_is_wolverines_one_instance()
    {
        var wolverine = app.Host.Services.GetRequiredService<MartenCoordinator>();
        wolverine.GetType().Name.ShouldBe("WolverineProjectionCoordinator");

        app.Host.Services.GetRequiredService<JasperFxCoordinator>().ShouldBeSameAs(wolverine);
        global::Bobcat.CritterStack.CritterStackHostExtensions.ProjectionCoordinators(app.Host.Services).ShouldHaveSingleItem().ShouldBeSameAs(wolverine);
    }

    [Fact]
    public async Task an_async_view_catches_up_in_the_first_specification()
    {
        var id = Guid.CreateVersion7();
        await GivenEvents<Tally>(id, new TallyOpened(), new TallyCounted());

        await WhenReceived(new CountTally(id));

        await ThenReadModel<Tally>(id, Specify<Tally>().With(x => x.Count, 2));
    }

    [Fact]
    public async Task an_async_view_catches_up_in_the_second_specification()
    {
        var id = Guid.CreateVersion7();
        await WhenReceived(new OpenTally(id));

        await ThenReadModel<Tally>(id, Specify<Tally>().With(x => x.Count, 0));
    }

    [Fact]
    public async Task an_async_view_catches_up_across_several_resets_in_a_row()
    {
        for (var i = 1; i <= 3; i++)
        {
            await ResetAsync(TestContext.Current.CancellationToken);

            var id = Guid.CreateVersion7();
            await GivenEvents<Tally>(id, new TallyOpened());
            for (var j = 0; j < i; j++) await WhenReceived(new CountTally(id));

            await ThenReadModel<Tally>(id, Specify<Tally>().With(x => x.Count, i));
        }
    }

    [Fact]
    public async Task a_pause_holds_until_the_resume()
    {
        // The GH-3519 wedge recovery re-drives every agent whose shard is stopped, once a CheckAssignmentPeriod. A pause
        // that only stopped the daemons left the agents registered over stopped shards, so the next pass restarted them
        // in the middle of the pause -- in the middle of a reset's truncation.
        var coordinator = app.Host.Services.GetRequiredService<JasperFxCoordinator>();
        await coordinator.PauseAsync();

        var id = Guid.CreateVersion7();
        try
        {
            var store = app.Host.Services.GetRequiredService<IDocumentStore>();
            await using (var session = store.LightweightSession())
            {
                session.Events.StartStream<Tally>(id, new TallyOpened(), new TallyCounted());
                await session.SaveChangesAsync(TestContext.Current.CancellationToken);
            }

            // Several passes of the Solo loop
            (await SpecAssert.ContinuallyAsync(async () =>
                {
                    await using var query = store.QuerySession();
                    return await query.LoadAsync<Tally>(id, TestContext.Current.CancellationToken) == null;
                }, 2.Seconds(), 250.Milliseconds(), cancellation: TestContext.Current.CancellationToken))
                .ShouldBeTrue("the async view advanced while its coordinator was paused: the Tally stays unbuilt for 2.Seconds()");
        }
        finally
        {
            await coordinator.ResumeAsync();
        }

        await ThenReadModel<Tally>(id, Specify<Tally>().With(x => x.Count, 1));
    }
}

// GH-6605: the application runs Balanced, as in production, and the test host overrides it with Wolverine's own Solo
// mode, which is what the scaffolded TestSupport does under managed distribution: managed distribution runs every
// projection on the one node, and starts faster than leader election
public sealed class TestSupportShapedHost : ManagedDistributionHost
{
    protected override string Schema => "bobcat_managed_reset_test_support";

    protected override bool SoloInTheApplication => false;

    protected override void Configure(IHostBuilder builder)
        => builder.ConfigureServices(services =>
        {
            services.DisableAllExternalWolverineTransports();
            services.RunWolverineInSoloMode();
        });
}

public class resetting_under_managed_distribution_in_a_test_support_host(TestSupportShapedHost app)
    : WolverineSpec(app.Host), IClassFixture<TestSupportShapedHost>, IAsyncLifetime
{
    public async ValueTask InitializeAsync()
    {
        ProjectionTimeout = 15.Seconds();
        await ResetAsync(TestContext.Current.CancellationToken);
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    [Fact]
    public void the_test_host_runs_wolverine_in_solo_mode()
        => app.Host.GetRuntime().Options.Durability.Mode.ShouldBe(DurabilityMode.Solo);

    [Fact]
    public async Task an_async_view_catches_up_in_one_specification()
    {
        var id = Guid.CreateVersion7();
        await GivenEvents<Tally>(id, new TallyOpened(), new TallyCounted());

        await WhenReceived(new CountTally(id));

        await ThenReadModel<Tally>(id, Specify<Tally>().With(x => x.Count, 2));
    }

    [Fact]
    public async Task an_async_view_catches_up_in_another_specification()
    {
        var id = Guid.CreateVersion7();
        await WhenReceived(new OpenTally(id));

        await ThenReadModel<Tally>(id, Specify<Tally>().With(x => x.Count, 0));
    }

    [Fact]
    public async Task an_async_view_catches_up_across_resets_in_a_row()
    {
        for (var i = 1; i <= 2; i++)
        {
            await ResetAsync(TestContext.Current.CancellationToken);

            var id = Guid.CreateVersion7();
            await WhenReceived(new OpenTally(id));
            for (var j = 0; j < i; j++) await WhenReceived(new CountTally(id));

            await ThenReadModel<Tally>(id, Specify<Tally>().With(x => x.Count, i));
        }
    }
}

public sealed class SoloHelperHost : ManagedDistributionHost
{
    protected override string Schema => "bobcat_managed_reset_solo";

    // What the scaffolded TestSupport used to add in its ConfigureServices
    protected override void Configure(IHostBuilder builder)
        => builder.ConfigureServices(services => services.MartenDaemonModeIsSolo());
}

public class marten_daemon_mode_is_solo_under_managed_distribution
{
    [Fact]
    public async Task the_host_is_refused_at_start_naming_the_helper()
    {
        var app = new SoloHelperHost();

        var ex = await Should.ThrowAsync<InvalidOperationException>(app.BuildAndStartAsync);

        ex.Message.ShouldContain("UseWolverineManagedEventSubscriptionDistribution");
        ex.Message.ShouldContain("MartenDaemonModeIsSolo()");
        ex.Message.ShouldContain("ExplicitProjectionCoordinator");
        ex.Message.ShouldContain("services.RunWolverineInSoloMode()");
    }
}
