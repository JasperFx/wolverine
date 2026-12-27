namespace Wolverine.Runtime.Agents;

/// <summary>
///     Optional companion to <see cref="IAgentFamily" /> for a family whose agents can be restricted by a
///     <b>pattern</b> rather than one exact agent URI. A pattern restriction is an ordinary
///     <see cref="AgentRestrictionType.Paused" /> <see cref="AgentRestriction" /> whose
///     <see cref="AgentRestriction.AgentUri" /> uses this family's <see cref="PatternScheme" />, so it needs no new
///     restriction type and no change to any node-persistence schema.
/// </summary>
/// <remarks>
///     <para>
///         The leader's assignment grid asks <see cref="Covers" /> about every agent it knows on every evaluation, so a
///         pattern keeps covering agents that did not exist when it was written -- a tenant database added after the
///         pause, for example. A node running a version of Wolverine that predates patterns reads the row as an exact
///         restriction for a URI that no agent has, which does nothing.
///     </para>
///     <para>
///         <see cref="Covers" /> must be a pure function of the two URIs: it is called on the leader's evaluation path
///         and from <see cref="AgentRestrictions.IsPaused" />, which listeners and the local reconciliation sweep call
///         too. The event-subscription family's version pattern
///         (<see cref="EventSubscriptionAgentFamily.VersionPatternSchemeName" />) is built in; register any other with
///         <see cref="AgentRestrictions.UsePatterns" />, which the node agent controller does for every registered
///         <see cref="IAgentFamily" /> that implements this interface.
///     </para>
/// </remarks>
public interface IAgentFamilyPatterns
{
    /// <summary>
    ///     The URI scheme of this family's pattern restrictions. Must differ from every agent family's
    ///     <see cref="IAgentFamily.Scheme" />, so an older node can never mistake a pattern for an agent.
    /// </summary>
    string PatternScheme { get; }

    /// <summary>
    ///     Whether the pattern restriction <paramref name="pattern" /> (a URI of <see cref="PatternScheme" />) covers
    ///     the agent <paramref name="agentUri" />. Return false for any URI this family does not recognise.
    /// </summary>
    bool Covers(Uri pattern, Uri agentUri);
}
