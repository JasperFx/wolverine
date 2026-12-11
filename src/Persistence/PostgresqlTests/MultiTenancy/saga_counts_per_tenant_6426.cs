using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests.Sagas;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace PostgresqlTests.MultiTenancy;

// GH-6426: under database-per-tenant message storage, each tenant's lightweight saga tables live in its own database.
// CountSagasAsync counts the named tenant's, and the metrics sweep counts each tenant against its own database, so the
// node that owns a tenant database's durability agent is the one that counts its sagas
public class saga_counts_per_tenant_6426 : MultiTenancyContext
{
    private static readonly string SagaTypeName = typeof(CountedSaga).FullName!;

    protected override void configureWolverine(WolverineOptions opts)
    {
        opts.Durability.Mode = DurabilityMode.Solo;
        opts.Durability.UpdateMetricsPeriod = 250.Milliseconds();
        opts.Durability.SagaCountPeriod = 250.Milliseconds();
        opts.Discovery.DisableConventionalDiscovery().IncludeType<CountedSaga>();
        opts.AddSagaType<CountedSaga>();

        opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "saga_counts_mt")
            .RegisterStaticTenants(tenants =>
            {
                tenants.Register("red", tenant1ConnectionString);
                tenants.Register("blue", tenant2ConnectionString);
            });

        opts.Services.AddResourceSetupOnStartup();
    }

    private Task<long> countAsync(string? tenantId)
        => theHost.GetRuntime().SagaStorage.CountSagasAsync(SagaTypeName, tenantId, TestContext.Current.CancellationToken);

    private Task startAsync(string tenantId)
        => theHost.TrackActivity().ExecuteAndWaitAsync(c =>
            c.InvokeForTenantAsync(tenantId, new StartCountedSaga(Guid.NewGuid().ToString())));

    [Fact]
    public async Task counts_each_tenant_in_its_own_database_and_the_sweep_publishes_them_per_database()
    {
        var runtime = theHost.GetRuntime();
        var observer = new SagaCountRecordingObserver(runtime.Observer);
        runtime.Observer = observer;

        var redBefore = await countAsync("red");
        var blueBefore = await countAsync("blue");
        var mainBefore = await countAsync(null);

        await startAsync("red");
        await startAsync("blue");
        await startAsync("blue");

        (await countAsync("red") - redBefore).ShouldBe(1);
        (await countAsync("blue") - blueBefore).ShouldBe(2);
        (await countAsync(null) - mainBefore).ShouldBe(0);

        var red = await countAsync("red");
        var blue = await countAsync("blue");

        await observer.WaitForTenantAsync(SagaTypeName, "red", red, 60.Seconds());
        await observer.WaitForTenantAsync(SagaTypeName, "blue", blue, 60.Seconds());

        // Each tenant is counted against its own database, and the default tenant against the main one
        var storage = (MultiTenantedMessageStore)runtime.Storage;
        var redDatabase = await storage.GetDatabaseAsync("red");
        var blueDatabase = await storage.GetDatabaseAsync("blue");

        var published = observer.Published.ToArray();
        published.Where(x => x.StoreUri == redDatabase.Uri).SelectMany(x => x.Counts)
            .ShouldAllBe(x => x.TenantId == "red");
        published.Where(x => x.StoreUri == blueDatabase.Uri).SelectMany(x => x.Counts)
            .ShouldAllBe(x => x.TenantId == "blue");
        published.Where(x => x.StoreUri == storage.Main.Uri).SelectMany(x => x.Counts)
            .ShouldAllBe(x => x.TenantId == null);

        // The gauge has one series per database, summed over its tenants: the tenant is not a tag
        var gauge = SagaGauge.Read(runtime.Meter, SagaTypeName);
        gauge.ShouldContain(red);
        gauge.ShouldContain(blue);
    }
}
