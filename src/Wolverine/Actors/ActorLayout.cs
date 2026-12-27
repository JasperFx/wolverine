namespace Wolverine.Actors;

/// <summary>
///     GH-6946. The layout of one actor topology, which every node has to agree on because an actor's slot is worked out
///     from it: how many slots, which version of the hashing places an identity in a slot, and how each actor type on the
///     topology is placed. The first node to start records it; every later node checks itself against it
/// </summary>
public sealed record ActorLayout
{
    /// <summary>
    ///     The version of the hashing that places an actor in a slot. Raised only if that hashing ever changes
    /// </summary>
    public const int CurrentHashing = 1;

    /// <summary>The topology's name</summary>
    public required string Topology { get; init; }

    /// <summary>How many slots the topology has</summary>
    public required int SlotCount { get; init; }

    /// <summary>The version of the hashing that places an identity in a slot</summary>
    public int Hashing { get; init; } = CurrentHashing;

    /// <summary>
    ///     How each actor type on the topology is placed, such as <c>device=identity;meter=tenant</c>, the actor types
    ///     in the order of their names
    /// </summary>
    public required string Placement { get; init; }

    /// <summary>When this layout was recorded</summary>
    public DateTimeOffset Recorded { get; init; }

    /// <summary>How each actor type is placed, by its alias, read from <see cref="Placement" /></summary>
    public IReadOnlyDictionary<string, string> PlacementByAlias()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in Placement.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var index = pair.IndexOf('=');
            if (index > 0) map[pair[..index]] = pair[(index + 1)..];
        }

        return map;
    }

    /// <summary>
    ///     What differs between this layout, a node's own, and the <paramref name="recorded" /> one, in words, such as
    ///     "12 slots where 8 are recorded". Empty when the node places every actor where the recorded layout does. An actor
    ///     type that only one side has is no difference: adding a type, or keeping one an older node still has, moves no
    ///     actor
    /// </summary>
    public IReadOnlyList<string> DifferencesFrom(ActorLayout recorded)
    {
        var differences = new List<string>();
        if (SlotCount != recorded.SlotCount)
            differences.Add($"{SlotCount} slots where {recorded.SlotCount} are recorded");
        if (Hashing != recorded.Hashing)
            differences.Add($"version {Hashing} of the slot hashing where version {recorded.Hashing} is recorded");

        var theirs = recorded.PlacementByAlias();
        foreach (var (alias, placement) in PlacementByAlias().OrderBy(x => x.Key, StringComparer.Ordinal))
        {
            if (theirs.TryGetValue(alias, out var recordedPlacement) && recordedPlacement != placement)
                differences.Add($"actor type '{alias}' placed by {placement} where placement by {recordedPlacement} is recorded");
        }

        return differences;
    }

    /// <summary>
    ///     This layout with the actor types the <paramref name="recorded" /> one has and this one does not added, so a node
    ///     that adds an actor type does not forget the types an older node still places on the topology
    /// </summary>
    public ActorLayout MergedWith(ActorLayout recorded, IEnumerable<string> placedElsewhere)
    {
        var map = new Dictionary<string, string>(PlacementByAlias(), StringComparer.Ordinal);
        var elsewhere = placedElsewhere.ToHashSet(StringComparer.Ordinal);
        foreach (var (alias, placement) in recorded.PlacementByAlias())
        {
            if (!map.ContainsKey(alias) && !elsewhere.Contains(alias)) map[alias] = placement;
        }

        return this with { Placement = WritePlacement(map) };
    }

    /// <summary>Write a placement as <see cref="Placement" /> holds it, the actor types in the order of their aliases</summary>
    public static string WritePlacement(IEnumerable<KeyValuePair<string, string>> placementByAlias) =>
        string.Join(";", placementByAlias.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key}={x.Value}"));

    public override string ToString() => $"{Topology}: {SlotCount} slots, hashing version {Hashing}, placement '{Placement}'";
}

/// <summary>
///     GH-6946. The optional part of an <see cref="IActorStore" /> that keeps the layout of each actor topology. A store
///     without it skips the layout check
/// </summary>
public interface IActorLayoutStore
{
    /// <summary>The recorded layout of that topology, or null when none was recorded</summary>
    Task<ActorLayout?> LoadLayoutAsync(string topology, CancellationToken token);

    /// <summary>Record the layout of its topology, replacing any recorded before</summary>
    Task SaveLayoutAsync(ActorLayout layout, CancellationToken token);
}
