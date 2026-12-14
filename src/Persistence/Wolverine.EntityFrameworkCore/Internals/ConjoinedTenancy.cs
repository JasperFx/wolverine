using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using ImTools;
using JasperFx;
using JasperFx.Core.Reflection;
using JasperFx.MultiTenancy;
using Microsoft.EntityFrameworkCore;
using Wolverine.RDBMS.MultiTenancy;

namespace Wolverine.EntityFrameworkCore.Internals;

/// <summary>
///     Tracks the tenant id that a conjoined-multi-tenant DbContext instance is pinned
///     to. The <see cref="ConjoinedDbContextBuilder{T}" /> pins every context it builds,
///     and both the tenant global query filter and the
///     <see cref="TenantStampingInterceptor" /> read the pinned value back through
///     <see cref="TenantIdOf" />.
/// </summary>
public static class ConjoinedTenancy
{
    /// <summary>
    ///     Name of the global query filter that Wolverine attaches to every
    ///     ITenanted entity of a conjoined-multi-tenant DbContext (named filters
    ///     require EF Core 10+)
    /// </summary>
    public const string QueryFilterName = "wolverine_conjoined_tenancy";

    /// <summary>
    ///     Name of the shadow property mapped for the SQL Server tenant ordinal
    ///     column on partitioned entities
    /// </summary>
    public const string TenantOrdinalPropertyName = "TenantOrdinal";

    // GH-6526. Each context is pinned to its tenant id and to the disabled tenants of the host that built it, so one
    // host disabling a tenant never refuses another host's writes in the same process
    private static readonly ConditionalWeakTable<DbContext, PinnedTenant> _tenants = new();

    private static ImHashMap<Type, ConjoinedTenancyOptions> _optionsByContextType =
        ImHashMap<Type, ConjoinedTenancyOptions>.Empty;

    private static ImHashMap<Type, ITenantPartitioning> _partitioningByContextType =
        ImHashMap<Type, ITenantPartitioning>.Empty;

    internal static void SetOptions(Type contextType, ConjoinedTenancyOptions options)
    {
        _optionsByContextType = _optionsByContextType.AddOrUpdate(contextType, options);
    }

    internal static bool IsConjoined(Type contextType)
    {
        return _optionsByContextType.TryFind(contextType, out _);
    }

    /// <summary>
    ///     The conjoined tenancy options this DbContext type was registered with
    /// </summary>
    public static ConjoinedTenancyOptions OptionsFor(Type contextType)
    {
        return _optionsByContextType.TryFind(contextType, out var options) ? options : new ConjoinedTenancyOptions();
    }

    internal static void RegisterPartitioning(Type contextType, ITenantPartitioning partitioning)
    {
        _partitioningByContextType = _partitioningByContextType.AddOrUpdate(contextType, partitioning);
    }

    internal static ITenantPartitioning? PartitioningFor(Type contextType)
    {
        return _partitioningByContextType.TryFind(contextType, out var partitioning) ? partitioning : null;
    }

    /// <summary>
    ///     GH-4586. Whether the tenant this context works for was switched off, according to the host that built the
    ///     context. A context Wolverine did not build has no tenant of its own, so nothing to refuse.
    /// </summary>
    internal static bool IsTenantDisabled(DbContext context, string tenantId)
    {
        return _tenants.TryGetValue(context, out var pinned) && pinned.Disabled != null &&
               pinned.Disabled.Contains(tenantId);
    }

    internal static bool IsPartitionedEntity(Microsoft.EntityFrameworkCore.Metadata.IReadOnlyEntityType entityType)
    {
        // GH-3542: sagas are partitioned too now. They were held back in v1 because the composite primary
        // key partitioning requires would change the generated saga load frames -- which it does, and
        // LoadEntityFrame handles it.
        return entityType.ClrType.CanBeCastTo<ITenanted>()
               && !entityType.IsOwned()
               && entityType.BaseType == null;
    }

    /// <summary>
    /// GH-3542. True for a partitioned entity whose composite identity has to be REAL in the EF model rather
    /// than existing only in the database.
    ///
    /// <para>
    /// Everything else keeps the db-only composite-PK trick -- the partition column joins the key inside the
    /// Weasel table customization while the EF model keeps the user's single key -- because those ids are
    /// store-generated and cannot collide across tenants. <b>Saga ids are app-assigned</b>, so the same trick
    /// would let two tenants pick the same saga id and have the second insert silently overwrite or collide
    /// with the first. A constraint that is only documented is a constraint that gets violated in production,
    /// and the failure mode here is a silent cross-tenant saga collision, so the identity is made real
    /// instead.
    /// </para>
    /// </summary>
    internal static bool NeedsCompositeModelKey(Microsoft.EntityFrameworkCore.Metadata.IReadOnlyEntityType entityType)
    {
        return IsPartitionedEntity(entityType) && entityType.ClrType.CanBeCastTo<Saga>();
    }

    internal static void Pin(DbContext context, string? tenantId, ConjoinedDisabledTenants? disabled = null)
    {
        _tenants.AddOrUpdate(context,
            new PinnedTenant(tenantId.IsDefaultTenant() ? StorageConstants.DefaultTenantId : tenantId!, disabled));
    }

    /// <summary>
    ///     The tenant id this DbContext instance is pinned to, or
    ///     StorageConstants.DefaultTenantId when the context was not built through
    ///     Wolverine's conjoined tenancy (e.g. contexts resolved for EF Core migrations)
    /// </summary>
    public static string TenantIdOf(DbContext context)
    {
        return _tenants.TryGetValue(context, out var pinned) ? pinned.TenantId : StorageConstants.DefaultTenantId;
    }
}

internal sealed record PinnedTenant(string TenantId, ConjoinedDisabledTenants? Disabled);

/// <summary>
///     GH-6526. The disabled tenants of one conjoined DbContext type in one host. It used to be a process-wide static,
///     so two hosts in one process (tests, or several apps in one process) shared it, and its read-modify-write
///     updates could lose a disable.
/// </summary>
internal sealed class ConjoinedDisabledTenants
{
    private ImmutableHashSet<string> _tenantIds = ImmutableHashSet<string>.Empty;

    public bool Contains(string tenantId) => Volatile.Read(ref _tenantIds).Contains(tenantId);

    public IReadOnlySet<string> Snapshot => Volatile.Read(ref _tenantIds);

    public void Disable(string tenantId) => ImmutableInterlocked.Update(ref _tenantIds, x => x.Add(tenantId));

    public void Enable(string tenantId) => ImmutableInterlocked.Update(ref _tenantIds, x => x.Remove(tenantId));

    public void Replace(ImmutableHashSet<string> tenantIds) => Volatile.Write(ref _tenantIds, tenantIds);
}
