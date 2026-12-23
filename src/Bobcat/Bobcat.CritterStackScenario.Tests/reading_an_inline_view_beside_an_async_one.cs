using JasperFx;
using JasperFx.Events.Projections;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Bobcat.CritterStack.ScenarioTests;

/// <summary>
/// A Marten store whose Wallet view is inline and whose WalletSummary view is async, on a host that runs no async daemon,
/// as a Wolverine host in <c>MediatorOnly</c> mode does. Nothing ever catches WalletSummary up.
/// </summary>
public sealed class DaemonlessMartenStoreHost : StoreHost
{
    private readonly string _schema = "bobcat_cs_daemonless";

    public override bool IsAvailable => PostgresEnvironment.IsCi || PostgresEnvironment.IsAvailable;

    public override string SkipReason => PostgresEnvironment.SkipReason;

    protected override IHost Build()
    {
        var builder = Microsoft.Extensions.Hosting.Host.CreateApplicationBuilder();
        builder.Services.AddMarten(opts =>
            {
                opts.Connection(PostgresEnvironment.ConnectionString);
                opts.DatabaseSchemaName = _schema;
                opts.AutoCreateSchemaObjects = AutoCreate.All;
                opts.DisableNpgsqlLogging = true;

                opts.Projections.Snapshot<Wallet>(SnapshotLifecycle.Inline);
                opts.Projections.Snapshot<WalletSummary>(SnapshotLifecycle.Async);
            })
            // No AddAsyncDaemon(): nothing runs the async projection
            .ApplyAllDatabaseChangesOnStartup();

        return builder.Build();
    }

    protected override async Task BeforeStartAsync()
    {
        await MartenDdl.Gate.WaitAsync();
        await dropSchemaAsync();
    }

    protected override void AfterStartAttempt() => MartenDdl.Gate.Release();

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        if (IsAvailable) await dropSchemaAsync();
    }

    private async Task dropSchemaAsync()
    {
        await using var connection = new Npgsql.NpgsqlConnection(PostgresEnvironment.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = $"DROP SCHEMA IF EXISTS {_schema} CASCADE";
        await command.ExecuteNonQueryAsync();
    }
}

/// <summary>
/// The read-model wait before <c>ThenReadModel</c> waited for every async projection in the store, not only the ones
/// that build the view being read. A read of a view an inline projection keeps, beside an unrelated async view that
/// no daemon runs, waited out the whole <c>ProjectionTimeout</c> and failed with
/// <see cref="ProjectionCatchUpTimeoutException" />, though the inline view was current as soon as its events were
/// saved. A view an async projection builds is still waited on.
/// </summary>
public class reading_an_inline_view_beside_an_async_one(DaemonlessMartenStoreHost store)
    : IClassFixture<DaemonlessMartenStoreHost>
{
    private CritterStackScenario newScenario() => new(store.Host) { ProjectionTimeout = TimeSpan.FromSeconds(2) };

    [Fact]
    public async Task an_inline_view_is_read_without_waiting_for_the_async_one()
    {
        Assert.SkipUnless(store.IsAvailable, store.SkipReason);
        var scenario = newScenario();
        var id = Guid.NewGuid();

        var recording = await Recordings.RecordAsync(async () =>
        {
            await scenario.GivenEvents<Wallet>(id, new WalletOpened(id, "Cal"));
            await scenario.WhenActing("the wallet is credited",
                services => EventStoreAuthoring.AppendAsync(services.EventStore(), typeof(Wallet), id, [new WalletCredited(id, 3)]));
            await scenario.ThenReadModel<Wallet>(id, Specifications.Specify<Wallet>().With(x => x.Balance, 3m));
        });

        recording.GatheredFailures().ShouldBeNull();

        // Nothing to catch up for the inline view, so no catch-up step either
        recording.Lines().ShouldNotContain(x => x.Contains("Wallet read model has caught up"));
    }

    [Fact]
    public async Task a_view_an_async_projection_builds_is_still_waited_on()
    {
        Assert.SkipUnless(store.IsAvailable, store.SkipReason);
        var scenario = newScenario();
        var id = Guid.NewGuid();

        await scenario.GivenEvents<Wallet>(id, new WalletOpened(id, "Dee"));

        // No daemon runs, so the async view never catches up
        var ex = await Should.ThrowAsync<ProjectionCatchUpTimeoutException>(() => scenario.ThenReadModel<WalletSummary>(id));
        ex.Wait.ShouldBe("the WalletSummary read model has caught up");
    }
}
