using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using JasperFx.Core;
using JasperFx;
using Wolverine.Transports;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. An actor's identity is a Uri, <c>actor://{name}/{id}</c>, or <c>actor://{name}/{tenant}/{id}</c> for
///     an actor that belongs to a tenant. <c>{name}</c> is the actor type's stable alias and <c>{id}</c> the saga id
///     as a string, Uri-escaped. The same id in two tenants is two different actors.
/// </summary>
public static class ActorIdentity
{
    public const string Scheme = "actor";

    /// <summary>
    ///     The longest actor identity Wolverine accepts. An actor's identity can be its messages' <c>GroupId</c>,
    ///     which the scheduled-message store keeps in a 500 character column
    /// </summary>
    public const int MaximumLength = 500;

    /// <summary>
    ///     The identity of one actor
    /// </summary>
    public static Uri UriFor(string alias, object id, string? tenantId = null)
    {
        return new Uri(StringFor(alias, IdToString(id), tenantId));
    }

    internal static string StringFor(string alias, string id, string? tenantId)
    {
        var tenant = NormalizeTenant(tenantId);
        return tenant == null
            ? $"{Scheme}://{alias}/{Uri.EscapeDataString(id)}"
            : $"{Scheme}://{alias}/{Uri.EscapeDataString(tenant)}/{Uri.EscapeDataString(id)}";
    }

    /// <summary>
    ///     Split an actor identity into its alias, tenant (null when it has none) and id
    /// </summary>
    public static bool TryParse(Uri uri, [NotNullWhen(true)] out string? alias, out string? tenantId,
        [NotNullWhen(true)] out string? id)
    {
        alias = null;
        tenantId = null;
        id = null;

        if (uri.Scheme != Scheme) return false;

        alias = uri.Host;
        var segments = uri.AbsolutePath.Trim('/').Split('/');
        switch (segments.Length)
        {
            case 1 when segments[0].IsNotEmpty():
                id = Uri.UnescapeDataString(segments[0]);
                return true;
            case 2:
                tenantId = Uri.UnescapeDataString(segments[0]);
                id = Uri.UnescapeDataString(segments[1]);
                return true;
            default:
                alias = null;
                return false;
        }
    }

    /// <summary>
    ///     GH-6343. The alias of an actor identity, <c>{name}</c> in <c>actor://{name}/...</c>, read without parsing a Uri.
    ///     Null for anything that is not an actor identity
    /// </summary>
    public static string? AliasOf(string? identity)
    {
        const string prefix = Scheme + "://";
        if (identity == null || !identity.StartsWith(prefix, StringComparison.Ordinal)) return null;

        var end = identity.IndexOf('/', prefix.Length);
        var alias = end < 0 ? identity[prefix.Length..] : identity[prefix.Length..end];
        return alias.Length == 0 ? null : alias;
    }

    internal static string? NormalizeTenant(string? tenantId)
    {
        if (tenantId.IsEmpty() || tenantId!.EqualsIgnoreCase(TransportConstants.Default) ||
            tenantId!.EqualsIgnoreCase(StorageConstants.DefaultTenantId))
        {
            return null;
        }

        return tenantId;
    }

    /// <summary>
    ///     The deterministic, non-negative hash that places an actor in a slot. Global partitioning hashes a
    ///     <c>GroupId</c> the same way, and the actor registry stores it so that a slot finds its actors with
    ///     <c>hash % slot_count = slot</c>
    /// </summary>
    public static long PlacementHash(string placementKey)
    {
        return Math.Abs((long)placementKey.GetDeterministicHashCode());
    }

    /// <summary>
    ///     The zero-based slot for a placement hash
    /// </summary>
    public static int SlotFor(long placementHash, int slotCount)
    {
        return (int)(placementHash % slotCount);
    }

    /// <summary>
    ///     An actor id as the string in its identity. A strong-typed identifier with a single <c>Value</c> uses that
    ///     value
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2075",
        Justification = "Actor id types come from handler discovery of actor types, which roots them.")]
    public static string IdToString(object id)
    {
        switch (id)
        {
            case string s:
                return s;
            case Guid g:
                return g.ToString();
            case int or long or short:
                return id.ToString()!;
        }

        var type = id.GetType();
        var value = type.GetProperty("Value", BindingFlags.Public | BindingFlags.Instance);
        if (value != null && value.GetIndexParameters().Length == 0)
        {
            var inner = value.GetValue(id);
            if (inner != null) return IdToString(inner);
        }

        return id.ToString()!;
    }
}
