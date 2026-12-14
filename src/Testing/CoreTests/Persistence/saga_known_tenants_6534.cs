using JasperFx.Descriptors;
using Wolverine.Configuration.Capabilities;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine.Persistence;
using Wolverine.Persistence.Sagas;
using Xunit;

namespace CoreTests.Persistence;

// GH-6534 / GH-6535: the saga count sweep counts, besides the tenants of a message database, each tenant a saga storage
// keeps apart there without a message database of its own: each conjoined tenant, or each of Fisher's tenant files
public class saga_known_tenants_6534
{
    private static readonly Uri TheStore = new("wolverinedb://test/main");
    private static readonly string TheSagaType = typeof(FirstCountedSaga).FullName!;

    [Fact]
    public async Task the_main_database_counts_the_default_tenant_and_each_known_tenant()
    {
        var storage = new TenantCountingSagaStorage(["red", "blue"]);
        storage.Counts[""] = 1;
        storage.Counts["red"] = 2;
        storage.Counts["blue"] = 3;

        var counts = await SagaCountSweep.CountAsync(storage, [null], NullLogger.Instance, TheStore, [],
            CancellationToken.None);

        counts.ShouldNotBeNull();
        counts.Select(x => (x.TenantId, x.Count)).ShouldBe([(null, 1), ("red", 2), ("blue", 3)]);
    }

    [Fact]
    public async Task a_tenant_database_is_not_asked_for_known_tenants()
    {
        var storage = new TenantCountingSagaStorage(["red", "blue"]);
        storage.Counts["green"] = 4;

        var counts = await SagaCountSweep.CountAsync(storage, ["green"], NullLogger.Instance, TheStore, [],
            CancellationToken.None);

        counts.ShouldNotBeNull();
        counts.Select(x => (x.TenantId, x.Count)).ShouldBe([("green", 4)]);
        storage.KnownTenantCalls.ShouldBe(0);
    }

    [Fact]
    public async Task a_failing_tenant_lookup_still_counts_the_default_tenant_and_is_logged_once()
    {
        var storage = new TenantCountingSagaStorage(["red"]) { FailKnownTenants = true };
        storage.Counts[""] = 5;
        var failing = new HashSet<string>();

        var counts = await SagaCountSweep.CountAsync(storage, [null], NullLogger.Instance, TheStore, failing,
            CancellationToken.None);

        counts.ShouldNotBeNull();
        counts.Select(x => (x.TenantId, x.Count)).ShouldBe([(null, 5)]);
        failing.ShouldContain(TheSagaType + "/*known tenants*");

        storage.FailKnownTenants = false;
        await SagaCountSweep.CountAsync(storage, [null], NullLogger.Instance, TheStore, failing, CancellationToken.None);
        failing.ShouldBeEmpty();
    }

    [Fact]
    public async Task the_runtime_saga_storage_routes_known_tenants_to_the_owning_storage()
    {
        var owner = new TenantCountingSagaStorage(["red"]);
        var other = new CountingSagaStorage(typeof(SecondCountedSaga));

        var aggregate = new AggregateSagaStoreDiagnostics([other, owner]);

        (await aggregate.KnownTenantsAsync(TheSagaType, CancellationToken.None)).ShouldBe(["red"]);
        (await aggregate.KnownTenantsAsync(typeof(SecondCountedSaga).FullName!, CancellationToken.None)).ShouldBeEmpty();
        (await aggregate.KnownTenantsAsync("Unknown", CancellationToken.None)).ShouldBeEmpty();
    }
}

// GH-6540: whether a tenant scopes a saga query is said only where a storage says so
public class saga_query_capabilities_scope_to_tenant_6540
{
    [Fact]
    public void no_storage_scopes_to_a_tenant_unless_it_says_so()
    {
        SagaQueryCapabilities.None.CanScopeToTenant.ShouldBeFalse();
        SagaQueryCapabilities.Full.CanScopeToTenant.ShouldBeFalse();
        SagaQueryCapabilities.PagingOnly("no filters").CanScopeToTenant.ShouldBeFalse();

        (SagaQueryCapabilities.Full with { CanScopeToTenant = true }).CanScopeToTenant.ShouldBeTrue();
    }

    [Fact]
    public void the_runtime_saga_storage_passes_on_the_owning_storages_answer()
    {
        var aggregate = new AggregateSagaStoreDiagnostics([new TenantCountingSagaStorage([])]);
        aggregate.GetQueryCapabilities(typeof(FirstCountedSaga).FullName!).CanScopeToTenant.ShouldBeTrue();
    }
}

internal sealed class TenantCountingSagaStorage : ISagaStoreDiagnostics, ISagaKnownTenants
{
    private readonly string[] _knownTenants;

    public TenantCountingSagaStorage(string[] knownTenants)
    {
        _knownTenants = knownTenants;
    }

    public Dictionary<string, long> Counts { get; } = new();
    public bool FailKnownTenants { get; set; }
    public int KnownTenantCalls { get; private set; }

    private static bool owns(string sagaTypeName)
        => sagaTypeName == typeof(FirstCountedSaga).FullName || sagaTypeName == nameof(FirstCountedSaga);

    public Task<IReadOnlyList<SagaDescriptor>> GetRegisteredSagasAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SagaDescriptor>>(
            [new SagaDescriptor(TypeDescriptor.For(typeof(FirstCountedSaga))) { StorageProvider = "Tenants" }]);

    public Task<SagaInstanceState?> ReadSagaAsync(string sagaTypeName, object identity, CancellationToken ct)
        => Task.FromResult<SagaInstanceState?>(null);

    public Task<IReadOnlyList<SagaInstanceState>> ListSagaInstancesAsync(string sagaTypeName, int count,
        CancellationToken ct)
        => Task.FromResult<IReadOnlyList<SagaInstanceState>>([]);

    public SagaQueryCapabilities GetQueryCapabilities(string sagaTypeName)
        => owns(sagaTypeName) ? SagaQueryCapabilities.Full with { CanScopeToTenant = true } : SagaQueryCapabilities.None;

    public bool SupportsSagaCounts(string sagaTypeName) => owns(sagaTypeName);

    public Task<long> CountSagasAsync(string sagaTypeName, string? tenantId, CancellationToken ct)
        => Task.FromResult(Counts.TryGetValue(tenantId ?? "", out var count) ? count : 0);

    public Task<IReadOnlyList<string>> KnownTenantsAsync(string sagaTypeName, CancellationToken ct)
    {
        KnownTenantCalls++;
        if (FailKnownTenants) throw new InvalidOperationException("The database is down");
        return Task.FromResult<IReadOnlyList<string>>(owns(sagaTypeName) ? _knownTenants : []);
    }
}
