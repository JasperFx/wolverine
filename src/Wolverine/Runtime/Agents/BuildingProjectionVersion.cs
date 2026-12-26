namespace Wolverine.Runtime.Agents;

/// <summary>
///     marten#6420. A projection version that some node builds next to the version that is served, read from the marker
///     that node published (<see cref="EventSubscriptionAgentFamily.BuildingMarkerFor" />).
/// </summary>
internal sealed record BuildingProjectionVersion(string StoreType, string StoreName, string Shard)
{
    /// <summary>
    ///     The version a marker is about, or null for any other capability.
    /// </summary>
    public static BuildingProjectionVersion? From(Uri capability)
    {
        if (!NodeAgentController.IsNodeMarker(capability) ||
            capability.Host != EventSubscriptionAgentFamily.BuildingMarkerHost)
        {
            return null;
        }

        // {store type}/{store name}/{projection}/{shard key}/{version}
        var parts = capability.AbsolutePath.Trim('/').ToLowerInvariant().Split('/', 3);
        return parts.Length == 3 ? new BuildingProjectionVersion(parts[0], parts[1], parts[2]) : null;
    }

    /// <summary>
    ///     Whether an agent runs this version, whatever its database and tenant. Asked for every agent on every
    ///     evaluation, so it takes the URI apart without allocating its segments.
    /// </summary>
    public bool Matches(Uri agentUri)
    {
        if (!agentUri.Host.Equals(StoreType, StringComparison.OrdinalIgnoreCase)) return false;

        // /{store name}/{database}/{projection}/{shard key}/{version}[/{tenant}]
        var path = agentUri.AbsolutePath.AsSpan(1);
        var endOfStore = path.IndexOf('/');
        if (endOfStore < 0 || !path[..endOfStore].Equals(StoreName, StringComparison.OrdinalIgnoreCase)) return false;

        path = path[(endOfStore + 1)..];
        var endOfDatabase = path.IndexOf('/');
        if (endOfDatabase < 0) return false;

        path = path[(endOfDatabase + 1)..];
        return path.StartsWith(Shard, StringComparison.OrdinalIgnoreCase) &&
               (path.Length == Shard.Length || path[Shard.Length] == '/');
    }
}
