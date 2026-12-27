namespace Wolverine.Runtime.Agents;

/// <summary>
///     What applying a change set's pattern restrictions did beyond the pattern rows themselves.
/// </summary>
/// <param name="NodesWithoutPatternSupport">
///     The numbers of the live nodes that do not advertise
///     <see cref="NodeAgentController.PatternRestrictionsCapabilityUri" />
/// </param>
/// <param name="CompatibilityRowsAdded">Exact rows written so a leader on one of those nodes honours a pattern pause</param>
/// <param name="CompatibilityRowsRemoved">Exact rows a resumed pattern had written, now cleared</param>
internal record PatternCompatibilityResult(
    IReadOnlyList<int> NodesWithoutPatternSupport,
    int CompatibilityRowsAdded,
    int CompatibilityRowsRemoved);

/// <summary>
///     Keeps a pattern agent restriction (see <see cref="IAgentFamilyPatterns" />) honoured in a cluster that still runs
///     nodes of an older Wolverine, which read a pattern row as an exact restriction for an agent that does not exist.
/// </summary>
/// <remarks>
///     <para>
///         When a pattern is paused while any live node lacks
///         <see cref="NodeAgentController.PatternRestrictionsCapabilityUri" />, the pause also writes an ordinary exact
///         <see cref="AgentRestrictionType.Paused" /> row for every agent the pattern covers <b>at that moment</b>: the
///         agents every node advertises or runs, plus what the writing node's own pattern-aware families enumerate.
///         An old leader honours those rows. Each row's id is
///         <see cref="AgentRestrictions.CompatibilityIdFor" /> of the pattern and the agent, so resuming the pattern
///         clears exactly those rows, and an operator's own exact pause of one of those agents stays.
///     </para>
///     <para>
///         The cost is bounded: one row per covered agent that exists when the pause is applied -- for a version
///         pause, one per database per tenant of that projection shard -- written once, in the same batch as the
///         pattern row, and only while the cluster is mixed. Nothing re-writes them later. So an agent that appears
///         after the pause (a tenant database added) is covered only by the pattern, which an old leader does not
///         read: while an old node leads, such an agent can run until a new node takes the leadership back.
///     </para>
/// </remarks>
/// <summary>
///     What <see cref="AgentRestrictionPatternCompatibility.MergeAndPersistAsync" /> read and wrote.
/// </summary>
internal record RestrictionWrite(
    IReadOnlyList<WolverineNode> Nodes,
    AgentRestrictions Merged,
    IReadOnlyList<AgentRestriction> Changes,
    PatternCompatibilityResult Compatibility);

internal static class AgentRestrictionPatternCompatibility
{
    /// <summary>
    ///     The storage half of applying an operator's restriction change: load the node table and the stored
    ///     restrictions, merge <paramref name="incoming" /> in, carry out its pattern restrictions (<see cref="Apply" />)
    ///     and persist the difference. The leader acts on it at its next assignment evaluation;
    ///     <see cref="IAgentRuntime.ApplyRestrictionsAsync" /> also runs that evaluation at once.
    /// </summary>
    public static async Task<RestrictionWrite> MergeAndPersistAsync(INodeAgentPersistence persistence,
        AgentRestrictions incoming, Func<AgentRestrictions, AgentRestrictions> usePatterns,
        IEnumerable<Uri> locallyKnownAgents, DateTimeOffset? staleBefore, CancellationToken cancellationToken)
    {
        var (nodes, merged) = await persistence.LoadNodeAgentStateAsync(cancellationToken);
        usePatterns(merged);
        usePatterns(incoming);

        merged.MergeChanges(incoming);
        var compatibility = Apply(incoming, merged, nodes, locallyKnownAgents, staleBefore);

        var changes = merged.FindChanges();
        await persistence.PersistAgentRestrictionsAsync(changes, cancellationToken);

        return new RestrictionWrite(nodes, merged, changes, compatibility);
    }

    /// <summary>
    ///     Carry out the pattern restrictions in <paramref name="incoming" /> on <paramref name="merged" />, the stored
    ///     restrictions the incoming change set has already been merged into: a paused pattern gets exact compatibility
    ///     rows if a live node needs them, a resumed (<see cref="AgentRestrictionType.None" />) pattern loses the ones it
    ///     wrote.
    /// </summary>
    /// <param name="incoming">The change set an operator asked for</param>
    /// <param name="merged">The stored restrictions with <paramref name="incoming" /> merged in</param>
    /// <param name="nodes">The node table</param>
    /// <param name="locallyKnownAgents">Agents the writing node enumerates now, beyond what the node table holds</param>
    /// <param name="staleBefore">A node whose last health check is older than this is not live, and does not count</param>
    public static PatternCompatibilityResult Apply(AgentRestrictions incoming, AgentRestrictions merged,
        IReadOnlyList<WolverineNode> nodes, IEnumerable<Uri> locallyKnownAgents, DateTimeOffset? staleBefore = null)
    {
        var patternChanges = incoming.Current.Where(x => merged.IsPattern(x.AgentUri)).ToArray();
        if (patternChanges.Length == 0)
        {
            return new PatternCompatibilityResult([], 0, 0);
        }

        var withoutSupport = nodes
            .Where(x => staleBefore == null || x.LastHealthCheck >= staleBefore.Value)
            .Where(x => !NodeAgentController.SupportsPatternRestrictions(x))
            .Select(x => x.AssignedNodeNumber)
            .Distinct()
            .OrderBy(x => x)
            .ToArray();

        var added = 0;
        var removed = 0;
        Uri[]? known = null;

        foreach (var change in patternChanges)
        {
            if (change.Type == AgentRestrictionType.Paused)
            {
                if (withoutSupport.Length == 0) continue;

                known ??= nodes
                    .SelectMany(x => x.Capabilities.Concat(x.ActiveAgents))
                    .Concat(locallyKnownAgents)
                    .Where(x => !NodeAgentController.IsNodeMarker(x) && !merged.IsPattern(x))
                    .Distinct()
                    .ToArray();

                added += merged.AddCompatibilityPauses(change.AgentUri, known);
            }
            else if (change.Type == AgentRestrictionType.None)
            {
                removed += merged.RemoveCompatibilityPauses(change.AgentUri);
            }
        }

        return new PatternCompatibilityResult(withoutSupport, added, removed);
    }
}
