using ImTools;

namespace Wolverine.RDBMS.MultiTenancy;

/// <summary>
///     GH-6526. Which tenants an administrative operation (add, disable, enable, remove) changed, and when, so that a
///     refresh or a cold lookup that read the tenants table before the change cannot write its stale reading over the
///     change afterward and bring a removed or disabled tenant back.
/// </summary>
/// <remarks>
///     Usage: read <see cref="Version" /> before reading the tenants table, then apply what was read under
///     <see cref="SyncRoot" />, leaving alone every tenant that <see cref="ChangedSince(string, long)" />. An
///     administrative operation writes the table first and then, under <see cref="SyncRoot" />, changes the cached
///     state and calls <see cref="RecordChange" />.
/// </remarks>
internal sealed class TenantChangeLedger
{
    private long _version;
    private ImHashMap<string, long> _changedAt = ImHashMap<string, long>.Empty;

    /// <summary>
    ///     The one lock that the cached tenant state is changed under
    /// </summary>
    public object SyncRoot { get; } = new();

    public long Version => Interlocked.Read(ref _version);

    /// <summary>
    ///     Call while holding <see cref="SyncRoot" />
    /// </summary>
    public void RecordChange(string tenantId)
    {
        var version = Interlocked.Increment(ref _version);
        _changedAt = _changedAt.AddOrUpdate(tenantId, version);
    }

    public bool ChangedSince(string tenantId, long version)
    {
        return _changedAt.TryFind(tenantId, out var changedAt) && changedAt > version;
    }

    public IEnumerable<string> ChangedSince(long version)
    {
        return _changedAt.Enumerate().Where(x => x.Value > version).Select(x => x.Key);
    }
}
