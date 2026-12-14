using JasperFx.Core;
using JasperFx.MultiTenancy;
using Shouldly;
using Weasel.Core;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.RDBMS.MultiTenancy;

namespace PostgresqlTests.MultiTenancy;

/// <summary>
/// GH-6526. MasterTenantSource applied what a refresh read from the tenants table after the read finished, with no
/// lock, so a tenant removed or disabled while the refresh was reading came back: the refresh put the removed tenant
/// back in the cache, and replaced the disabled set with the one it read before the disable. A fake registry holds the
/// refresh between its read and its apply, so the race is deterministic. No database is needed.
/// </summary>
public class master_tenant_source_races_6526
{
    private const string ConnectionString = "Host=localhost;Database=tenant6526";

    private readonly GatedTenantRegistry theRegistry = new();
    private readonly MasterTenantSource theSource;

    public master_tenant_source_races_6526()
    {
        theSource = new MasterTenantSource(theRegistry, new WolverineOptions());
    }

    [Fact]
    public async Task a_refresh_that_read_before_a_removal_does_not_bring_the_tenant_back()
    {
        await theSource.AddTenantAsync("one", ConnectionString);

        var refresh = theRegistry.HoldNextLoadOfTenants(() => theSource.RefreshAsync());
        await theRegistry.LoadOfTenantsHeld;

        await theSource.RemoveTenantAsync("one");

        theRegistry.ReleaseHeldLoad();
        await refresh;

        theSource.AllActiveByTenant().ShouldNotContain(x => x.TenantId == "one");
        await Should.ThrowAsync<UnknownTenantIdException>(async () => await theSource.FindAsync("one"));
    }

    [Fact]
    public async Task a_refresh_that_read_before_a_disable_does_not_enable_the_tenant_again()
    {
        await theSource.AddTenantAsync("two", ConnectionString);

        var refresh = theRegistry.HoldNextLoadOfDisabled(() => theSource.RefreshAsync());
        await theRegistry.LoadOfDisabledHeld;

        await theSource.DisableTenantAsync("two");

        theRegistry.ReleaseHeldLoad();
        await refresh;

        theSource.AllActiveByTenant().ShouldNotContain(x => x.TenantId == "two");
        await Should.ThrowAsync<DisabledTenantException>(async () => await theSource.FindAsync("two"));
    }

    [Fact]
    public async Task a_refresh_that_read_before_an_enable_does_not_disable_the_tenant_again()
    {
        await theSource.AddTenantAsync("three", ConnectionString);
        await theSource.DisableTenantAsync("three");

        var refresh = theRegistry.HoldNextLoadOfDisabled(() => theSource.RefreshAsync());
        await theRegistry.LoadOfDisabledHeld;

        await theSource.EnableTenantAsync("three");

        theRegistry.ReleaseHeldLoad();
        await refresh;

        (await theSource.FindAsync("three")).ShouldContain("tenant6526");
    }

    [Fact]
    public async Task a_cold_lookup_that_read_before_a_removal_does_not_cache_the_tenant()
    {
        await theRegistry.AddTenantRecordAsync("four", ConnectionString);

        var lookup = theRegistry.HoldNextLoadOfDisabled(async () => await theSource.FindAsync("four"));
        await theRegistry.LoadOfDisabledHeld;

        await theSource.RemoveTenantAsync("four");

        theRegistry.ReleaseHeldLoad();
        await Should.ThrowAsync<UnknownTenantIdException>(lookup);

        theSource.AllActiveByTenant().ShouldNotContain(x => x.TenantId == "four");
    }
}

/// <summary>
/// An in-memory tenants table that can hold the next read between taking its snapshot and answering it
/// </summary>
internal class GatedTenantRegistry : ITenantDatabaseRegistry
{
    private readonly object _lock = new();
    private readonly Dictionary<string, (string ConnectionString, bool Disabled)> _rows = new();

    private TaskCompletionSource? _holdTenants;
    private TaskCompletionSource? _holdDisabled;
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _tenantsHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _disabledHeld = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task LoadOfTenantsHeld => _tenantsHeld.Task;
    public Task LoadOfDisabledHeld => _disabledHeld.Task;

    public Task HoldNextLoadOfTenants(Func<Task> action)
    {
        _holdTenants = _release;
        return Task.Run(action);
    }

    public Task HoldNextLoadOfDisabled(Func<Task> action)
    {
        _holdDisabled = _release;
        return Task.Run(action);
    }

    public void ReleaseHeldLoad() => _release.TrySetResult();

    public IDatabaseProvider Provider => PostgresqlProvider.Instance;

    public Task<string> TryFindTenantConnectionString(string tenantId)
    {
        lock (_lock)
        {
            return Task.FromResult(_rows.TryGetValue(tenantId, out var row) ? row.ConnectionString : string.Empty);
        }
    }

    public async Task<IReadOnlyList<Assignment<string>>> LoadAllTenantConnectionStrings()
    {
        List<Assignment<string>> snapshot;
        lock (_lock)
        {
            snapshot = _rows.Select(x => new Assignment<string>(x.Key, x.Value.ConnectionString)).ToList();
        }

        var hold = Interlocked.Exchange(ref _holdTenants, null);
        if (hold != null)
        {
            _tenantsHeld.TrySetResult();
            await hold.Task;
        }

        return snapshot;
    }

    public async Task<IReadOnlyList<string>> LoadDisabledTenantIdsAsync()
    {
        List<string> snapshot;
        lock (_lock)
        {
            snapshot = _rows.Where(x => x.Value.Disabled).Select(x => x.Key).ToList();
        }

        var hold = Interlocked.Exchange(ref _holdDisabled, null);
        if (hold != null)
        {
            _disabledHeld.TrySetResult();
            await hold.Task;
        }

        return snapshot;
    }

    public Task AddTenantRecordAsync(string tenantId, string connectionString)
    {
        lock (_lock) _rows[tenantId] = (connectionString, false);
        return Task.CompletedTask;
    }

    public Task SetTenantDisabledAsync(string tenantId, bool disabled)
    {
        lock (_lock)
        {
            if (_rows.TryGetValue(tenantId, out var row)) _rows[tenantId] = row with { Disabled = disabled };
        }

        return Task.CompletedTask;
    }

    public Task DeleteTenantRecordAsync(string tenantId)
    {
        lock (_lock) _rows.Remove(tenantId);
        return Task.CompletedTask;
    }
}
