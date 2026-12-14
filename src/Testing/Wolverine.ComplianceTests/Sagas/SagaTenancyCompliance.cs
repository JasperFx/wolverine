using JasperFx.Documents;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.ComplianceTests.Sagas;

/// <summary>
/// Shared plumbing for the saga tenancy specs (GH-6533, GH-6534, GH-6535, GH-6539, GH-6540): a host restricted to the
/// counted, retained and idle sagas, and the reads the specs make through <see cref="IWolverineRuntime.SagaStorage" />.
/// </summary>
public abstract class SagaTenancyContext : IAsyncLifetime
{
    protected static readonly string CountedSagaName = typeof(CountedSaga).FullName!;
    protected static readonly string RetainedSagaName = typeof(RetainedSaga).FullName!;
    protected static readonly string IdleSagaName = typeof(IdleDiagnosticsSaga).FullName!;

    protected IHost Host { get; private set; } = null!;

    protected ISagaStoreDiagnostics Sagas => Host.GetRuntime().SagaStorage;

    protected ISagaIdleDiagnostics Idle => (ISagaIdleDiagnostics)Host.GetRuntime().SagaStorage;

    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Create any databases the storage needs, before the host starts</summary>
    protected virtual Task CreateDatabasesAsync() => Task.CompletedTask;

    /// <summary>
    /// Configure the saga storage under test. Handler discovery is already restricted to <see cref="CountedSaga" />,
    /// <see cref="RetainedSaga" /> and <see cref="IdleDiagnosticsSaga" />, and the host runs in Solo mode.
    /// </summary>
    protected abstract void ConfigureStorage(WolverineOptions opts);

    /// <summary>Release anything <see cref="ConfigureStorage" /> created, such as SQLite database files.</summary>
    protected virtual ValueTask CleanUpAsync() => ValueTask.CompletedTask;

    public async ValueTask InitializeAsync()
    {
        await CreateDatabasesAsync();

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<CountedSaga>()
                    .IncludeType<RetainedSaga>()
                    .IncludeType<IdleDiagnosticsSaga>();
                opts.Durability.Mode = DurabilityMode.Solo;
                ConfigureStorage(opts);
            }).StartAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
        await CleanUpAsync();
    }

    protected static string NewRun() => Guid.NewGuid().ToString("N");

    protected Task InvokeAsync(string tenantId, object message)
        => Host.TrackActivity().ExecuteAndWaitAsync(c => c.InvokeForTenantAsync(tenantId, message));

    /// <summary>One run's <see cref="CountedSaga" /> instances of a tenant: the databases outlive a test run</summary>
    protected Task<SagaQueryResult> QueryRunAsync(string? tenantId, string run)
        => Sagas.QuerySagasAsync(CountedSagaName,
            new DocumentQueryOptions(1, 50) { TenantId = tenantId, Where = "Id.StartsWith(@0)", Arguments = [run] },
            Token);

    /// <summary>
    /// The counts the durability metrics sweep takes for <see cref="CountedSaga" />, across every message database, as
    /// each database's sweep takes them (<see cref="SagaCountSweep" />)
    /// </summary>
    protected async Task<IReadOnlyList<SagaCount>> SweepCountsAsync()
    {
        var runtime = Host.GetRuntime();
        var stores = new List<IMessageStore>();
        if (runtime.Storage is MultiTenantedMessageStore multiTenanted)
        {
            stores.Add(multiTenanted.Main);
            stores.AddRange(multiTenanted.ActiveDatabases());
        }
        else
        {
            stores.Add(runtime.Storage);
        }

        var counts = new List<SagaCount>();
        foreach (var store in stores.DistinctBy(x => x.Uri))
        {
            var tenants = SagaCountSweep.TenantsCountedWith(runtime, store);
            if (tenants.Count == 0) continue;

            var failing = new HashSet<string>();
            // The host's logger, so a count that fails says why in the test output
            var swept = await SagaCountSweep.CountAsync(runtime.SagaStorage, tenants,
                Host.Services.GetRequiredService<ILoggerFactory>().CreateLogger("SagaCountSweep"), store.Uri, failing,
                Token);

            failing.ShouldBeEmpty();
            if (swept != null) counts.AddRange(swept.Where(x => x.SagaType == CountedSagaName));
        }

        return counts;
    }

    protected static long CountOf(IReadOnlyList<SagaCount> counts, string? tenantId)
        => counts.Where(x => x.TenantId == tenantId).Sum(x => x.Count);

    protected ISagaRetentionSweeper RetentionSweeper()
        => Host.Services.GetServices<ISagaStoreDiagnostics>().OfType<ISagaRetentionSweeper>()
            .First(x => x.SagaTypesForRetention().Contains(typeof(RetainedSaga)));
}

/// <summary>
/// GH-6533 / GH-6535 / GH-6539 / GH-6540. A saga storage with a database per tenant and no default tenant: the tenants
/// <see cref="Red" /> and <see cref="Blue" /> each in a database of their own, as Marten and Polecat keep them with
/// <c>MultiTenantedDatabases</c>, and Fisher with a file per tenant.
/// </summary>
public abstract class SagaDatabasePerTenantCompliance : SagaTenancyContext
{
    public const string Red = "red";
    public const string Blue = "blue";

    [Fact]
    public void a_tenant_is_scoped_in_the_query_capabilities()
    {
        Sagas.GetQueryCapabilities(CountedSagaName).CanScopeToTenant.ShouldBeTrue();
    }

    [Fact]
    public async Task a_tenants_sagas_are_queried_in_that_tenants_database()
    {
        var run = NewRun();
        await InvokeAsync(Red, new StartCountedSaga($"{run}-r1"));
        await InvokeAsync(Blue, new StartCountedSaga($"{run}-b1"));
        await InvokeAsync(Blue, new StartCountedSaga($"{run}-b2"));

        (await QueryRunAsync(Red, run)).Instances.Select(x => x.Identity).ShouldBe([$"{run}-r1"]);
        (await QueryRunAsync(Blue, run)).Instances.Select(x => x.Identity).ShouldBe([$"{run}-b1", $"{run}-b2"]);
    }

    // GH-6533: the retention sweep opened a session without a tenant, so completed sagas past retention were never
    // deleted from a tenant's database
    [Fact]
    public async Task completed_sagas_past_retention_are_deleted_from_every_tenant_database()
    {
        var run = NewRun();
        await InvokeAsync(Red, new StartAndFinishRetainedSaga($"{run}-r"));
        await InvokeAsync(Blue, new StartAndFinishRetainedSaga($"{run}-b"));

        (await Sagas.ReadSagaAsync(RetainedSagaName, $"{run}-r", Red, Token)).ShouldNotBeNull().IsCompleted.ShouldBeTrue();
        (await Sagas.ReadSagaAsync(RetainedSagaName, $"{run}-b", Blue, Token)).ShouldNotBeNull().IsCompleted.ShouldBeTrue();

        var deleted = await RetentionSweeper().DeleteCompletedSagasAsync(typeof(RetainedSaga),
            DateTimeOffset.UtcNow.AddMinutes(5), Token);
        deleted.ShouldBeGreaterThanOrEqualTo(2);

        (await Sagas.ReadSagaAsync(RetainedSagaName, $"{run}-r", Red, Token)).ShouldBeNull();
        (await Sagas.ReadSagaAsync(RetainedSagaName, $"{run}-b", Blue, Token)).ShouldBeNull();
    }

    // GH-6533: the idle queries opened a session without a tenant too
    [Fact]
    public async Task idle_sagas_are_counted_and_queried_per_tenant()
    {
        var run = NewRun();
        var before = DateTimeOffset.UtcNow;
        await Task.Delay(50, Token);

        await InvokeAsync(Red, new StartIdleDiagnosticsSaga($"{run}-r1", "red"));
        await InvokeAsync(Blue, new StartIdleDiagnosticsSaga($"{run}-b1", "blue"));
        await InvokeAsync(Blue, new StartIdleDiagnosticsSaga($"{run}-b2", "blue"));

        await Task.Delay(50, Token);
        var after = DateTimeOffset.UtcNow;

        (await Idle.CountIdleSagasAsync(IdleSagaName, after, Red, Token) -
         await Idle.CountIdleSagasAsync(IdleSagaName, before, Red, Token)).ShouldBe(1);
        (await Idle.CountIdleSagasAsync(IdleSagaName, after, Blue, Token) -
         await Idle.CountIdleSagasAsync(IdleSagaName, before, Blue, Token)).ShouldBe(2);

        var blue = await Idle.QuerySagasByLastModifiedAsync(IdleSagaName, new SagaLastModifiedRange(before, after),
            new DocumentQueryOptions(1, 50) { TenantId = Blue }, Token);
        blue.Instances.Select(x => x.Identity).OrderBy(x => x).ShouldBe([$"{run}-b1", $"{run}-b2"]);
    }

    // GH-6539: no tenant on a store with no default tenant is refused clearly, not with the store's own refusal
    [Fact]
    public async Task no_tenant_is_refused_for_queries_reads_and_completes()
    {
        var query = await Should.ThrowAsync<DocumentCriteriaNotSupportedException>(() =>
            Sagas.QuerySagasAsync(CountedSagaName, new DocumentQueryOptions(1, 10), Token));
        query.Criterion.ShouldBe(nameof(DocumentQueryOptions.TenantId));
        query.Message.ShouldContain("no default tenant");

        var list = await Should.ThrowAsync<DocumentCriteriaNotSupportedException>(() =>
            Sagas.ListSagaInstancesAsync(CountedSagaName, 10, Token));
        list.Criterion.ShouldBe(nameof(DocumentQueryOptions.TenantId));

        var idle = await Should.ThrowAsync<DocumentCriteriaNotSupportedException>(() =>
            Idle.CountIdleSagasAsync(IdleSagaName, DateTimeOffset.UtcNow, null, Token));
        idle.Criterion.ShouldBe(nameof(DocumentQueryOptions.TenantId));

        var read = await Should.ThrowAsync<Exception>(() => Sagas.ReadSagaAsync(CountedSagaName, "nobody", Token));
        read.ShouldBeAssignableTo<NotSupportedException>();
        read.Message.ShouldContain("no default tenant");

        Sagas.SupportsSagaCompletion(CountedSagaName, null).ShouldBeFalse();
        Sagas.SupportsSagaCompletion(CountedSagaName, Red).ShouldBeTrue();

        var complete = await Should.ThrowAsync<Exception>(() =>
            Sagas.CompleteSagaAsync(CountedSagaName, "nobody", "An operator ended it", Token));
        complete.ShouldBeAssignableTo<NotSupportedException>();
        complete.Message.ShouldContain("no default tenant");
    }

    // GH-6535: each tenant is counted where it is kept, and no count is reported for a default tenant there is none of
    [Fact]
    public async Task the_count_sweep_counts_each_tenant()
    {
        var before = await SweepCountsAsync();

        var run = NewRun();
        await InvokeAsync(Red, new StartCountedSaga($"{run}-r1"));
        await InvokeAsync(Blue, new StartCountedSaga($"{run}-b1"));
        await InvokeAsync(Blue, new StartCountedSaga($"{run}-b2"));

        var after = await SweepCountsAsync();

        (CountOf(after, Red) - CountOf(before, Red)).ShouldBe(1);
        (CountOf(after, Blue) - CountOf(before, Blue)).ShouldBe(2);
        after.ShouldNotContain(x => x.TenantId == null);
    }
}

/// <summary>
/// GH-6534 / GH-6533 / GH-6540. A saga storage that keeps every tenant's sagas in one database, told apart by a tenant
/// column (conjoined tenancy), with default tenant usage on or off as <see cref="DefaultTenantUsageEnabled" /> says.
/// Each test uses tenants of its own, so their counts are exact whatever earlier runs left behind.
/// </summary>
public abstract class SagaConjoinedTenancyCompliance : SagaTenancyContext
{
    /// <summary>Whether the store under test keeps a default tenant (Marten's and Polecat's DefaultTenantUsageEnabled)</summary>
    protected abstract bool DefaultTenantUsageEnabled { get; }

    [Fact]
    public void a_tenant_is_scoped_in_the_query_capabilities()
    {
        Sagas.GetQueryCapabilities(CountedSagaName).CanScopeToTenant.ShouldBeTrue();
    }

    // GH-6534: the count sweep counted only the default tenant's sagas of the one database, and none at all without a
    // default tenant. Each known tenant is counted now
    [Fact]
    public async Task the_count_sweep_counts_each_conjoined_tenant()
    {
        var run = NewRun();
        var red = $"red{run}";
        var blue = $"blue{run}";

        await InvokeAsync(red, new StartCountedSaga($"{run}-r1"));
        await InvokeAsync(blue, new StartCountedSaga($"{run}-b1"));
        await InvokeAsync(blue, new StartCountedSaga($"{run}-b2"));

        var counts = await SweepCountsAsync();

        CountOf(counts, red).ShouldBe(1);
        CountOf(counts, blue).ShouldBe(2);
        counts.Any(x => x.TenantId == null).ShouldBe(DefaultTenantUsageEnabled);
    }

    // GH-6533: the retention sweep deleted only the default tenant's completed sagas, or failed without a default tenant
    [Fact]
    public async Task completed_sagas_past_retention_are_deleted_for_every_tenant()
    {
        var run = NewRun();
        var red = $"red{run}";
        var blue = $"blue{run}";

        await InvokeAsync(red, new StartAndFinishRetainedSaga($"{run}-r"));
        await InvokeAsync(blue, new StartAndFinishRetainedSaga($"{run}-b"));

        (await Sagas.ReadSagaAsync(RetainedSagaName, $"{run}-r", red, Token)).ShouldNotBeNull();
        (await Sagas.ReadSagaAsync(RetainedSagaName, $"{run}-b", blue, Token)).ShouldNotBeNull();

        var deleted = await RetentionSweeper().DeleteCompletedSagasAsync(typeof(RetainedSaga),
            DateTimeOffset.UtcNow.AddMinutes(5), Token);
        deleted.ShouldBeGreaterThanOrEqualTo(2);

        (await Sagas.ReadSagaAsync(RetainedSagaName, $"{run}-r", red, Token)).ShouldBeNull();
        (await Sagas.ReadSagaAsync(RetainedSagaName, $"{run}-b", blue, Token)).ShouldBeNull();
    }

    [Fact]
    public async Task idle_sagas_are_counted_per_tenant()
    {
        var run = NewRun();
        var red = $"red{run}";

        await InvokeAsync(red, new StartIdleDiagnosticsSaga($"{run}-r1", "red"));
        await Task.Delay(50, Token);

        (await Idle.CountIdleSagasAsync(IdleSagaName, DateTimeOffset.UtcNow, red, Token)).ShouldBe(1);
        (await Idle.CountIdleSagasAsync(IdleSagaName, DateTimeOffset.UtcNow, $"blue{run}", Token)).ShouldBe(0);
    }
}

/// <summary>
/// GH-6540. One rule for every saga storage: a storage without tenancy for a saga type refuses a named tenant, rather
/// than answer for it with every tenant's sagas, and says so in <see cref="SagaQueryCapabilities.CanScopeToTenant" />.
/// The storage under test keeps one database, with no conjoined tenancy.
/// </summary>
public abstract class SagaTenantRefusalCompliance : SagaTenancyContext
{
    /// <summary>
    /// Whether reading one saga with a named tenant is refused too. The document stores refuse it (GH-6540). The
    /// lightweight RDBMS tables and EF Core read it from the one database, where every tenant's sagas are kept
    /// (GH-6336), because a saga's id finds the same saga whatever tenant it is read for.
    /// </summary>
    protected virtual bool RefusesTenantReads => true;

    [Fact]
    public void a_tenant_is_not_scoped_in_the_query_capabilities()
    {
        var capabilities = Sagas.GetQueryCapabilities(CountedSagaName);
        capabilities.CanQuery.ShouldBeTrue();
        capabilities.CanScopeToTenant.ShouldBeFalse();
    }

    [Fact]
    public async Task a_query_for_a_tenant_is_refused()
    {
        var refused = await Should.ThrowAsync<DocumentCriteriaNotSupportedException>(() =>
            Sagas.QuerySagasAsync(CountedSagaName, new DocumentQueryOptions(1, 10) { TenantId = "red" }, Token));
        refused.Criterion.ShouldBe(nameof(DocumentQueryOptions.TenantId));
    }

    [Fact]
    public async Task a_count_for_a_tenant_is_refused()
    {
        var refused = await Should.ThrowAsync<DocumentCriteriaNotSupportedException>(() =>
            Sagas.CountSagasAsync(CountedSagaName, "red", Token));
        refused.Criterion.ShouldBe(nameof(DocumentQueryOptions.TenantId));
    }

    [Fact]
    public async Task an_idle_query_for_a_tenant_is_refused()
    {
        await Should.ThrowAsync<DocumentCriteriaNotSupportedException>(() =>
            Idle.CountIdleSagasAsync(IdleSagaName, DateTimeOffset.UtcNow, "red", Token));
    }

    [Fact]
    public async Task a_read_for_a_tenant_is_refused()
    {
        var id = NewRun();
        await InvokeAsync("red", new StartCountedSaga(id));

        if (RefusesTenantReads)
        {
            var refused = await Should.ThrowAsync<Exception>(() => Sagas.ReadSagaAsync(CountedSagaName, id, "red", Token));
            refused.ShouldBeAssignableTo<NotSupportedException>();
        }
        else
        {
            (await Sagas.ReadSagaAsync(CountedSagaName, id, "red", Token)).ShouldNotBeNull();
        }

        // Without a tenant, the one database is read as before
        (await Sagas.ReadSagaAsync(CountedSagaName, id, Token)).ShouldNotBeNull();
    }
}

/// <summary>
/// GH-6540. A saga storage under database-per-tenant message storage that keeps a default tenant in the main database,
/// as the lightweight RDBMS saga tables do: <see cref="DocumentQueryOptions.TenantId" /> reads the tenant's own
/// database. Counts are compared by difference, because the databases outlive a run and the lightweight tables cannot
/// filter on a saga member.
/// </summary>
public abstract class SagaQueriesPerTenantCompliance : SagaTenancyContext
{
    public const string Red = "red";
    public const string Blue = "blue";

    private Task<SagaQueryResult> queryAsync(string? tenantId)
        => Sagas.QuerySagasAsync(CountedSagaName,
            new DocumentQueryOptions(1, SagaQueryCriteria.MaxPageSize) { TenantId = tenantId }, Token);

    [Fact]
    public void a_tenant_is_scoped_in_the_query_capabilities()
    {
        Sagas.GetQueryCapabilities(CountedSagaName).CanScopeToTenant.ShouldBeTrue();
    }

    [Fact]
    public async Task a_tenants_sagas_are_queried_in_that_tenants_database()
    {
        var redBefore = (await queryAsync(Red)).TotalCount;
        var blueBefore = (await queryAsync(Blue)).TotalCount;
        var mainBefore = (await queryAsync(null)).TotalCount;

        var run = NewRun();
        await InvokeAsync(Red, new StartCountedSaga($"{run}-r1"));
        await InvokeAsync(Blue, new StartCountedSaga($"{run}-b1"));
        await InvokeAsync(Blue, new StartCountedSaga($"{run}-b2"));

        var red = await queryAsync(Red);
        (red.TotalCount - redBefore).ShouldBe(1);
        red.Instances.Select(x => x.Identity.ToString()).ShouldContain($"{run}-r1");
        red.Instances.Select(x => x.Identity.ToString()).ShouldNotContain($"{run}-b1");

        var blue = await queryAsync(Blue);
        (blue.TotalCount - blueBefore).ShouldBe(2);
        blue.Instances.Select(x => x.Identity.ToString()).ShouldContain($"{run}-b2");

        ((await queryAsync(null)).TotalCount - mainBefore).ShouldBe(0);
    }
}
