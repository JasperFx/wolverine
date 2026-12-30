using System.Text;

namespace Wolverine.Runtime.Agents;

/// <summary>
///     GH-3748 / GH-3750: asks a node which of the named agents are actually running there right now.
///
///     <para>This is the leader's progress probe for an in-flight batched agent command. The old protocol
///     gave the leader exactly one bit of information — the final <see cref="AgentsStarted" /> /
///     <see cref="AgentsStopped" /> reply — and when slow agent work outran the reply window, the leader
///     had to treat the whole chunk as failed and re-place agents that were mid-start on the very node it
///     gave up on. Answering this query costs the destination a read of its in-memory agent registry, so
///     the leader can wait on <i>observed progress</i> instead of a clock.</para>
///
///     <para>The report names the requested agents that are currently running. The complement is
///     deliberately direction-agnostic: a leader waiting on starts reads the running set as confirmation,
///     and a leader waiting on stops reads the missing set as confirmation — an agent this node has never
///     seen is exactly as stopped as one it just stopped.</para>
/// </summary>
internal record QueryAgentPresence(Uri[] AgentUris) : IAgentCommand, ISerializable
{
    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        // GH-7103: what is on its way is read first. An agent goes from there to running, so read the other way around, one
        // that came up in between would be in neither
        var starting = (runtime as WolverineRuntime)?.NodeController?.StartsUnderWay(AgentUris);

        var running = new HashSet<Uri>(runtime.Agents.AllRunningAgentUris());
        var present = AgentUris.Where(running.Contains).ToArray();

        return Task.FromResult<AgentCommands>(
            [new AgentPresenceReport(present) { Starting = starting?.Where(x => !running.Contains(x)).ToArray() }]);
    }

    // See AgentUriSet: value equality over the agents, independent of their order.
    public virtual bool Equals(QueryAgentPresence? other)
        => other is not null && AgentUriSet.AreEquivalent(AgentUris, other.AgentUris);

    public override int GetHashCode() => AgentUriSet.HashOf(AgentUris);

    public byte[] Write()
    {
        return AgentUriList.Write(AgentUris);
    }

    public static object Read(byte[] bytes)
    {
        return new QueryAgentPresence(AgentUriList.Read(bytes));
    }
}

/// <summary>
///     The answer to <see cref="QueryAgentPresence" />: which of the queried agents are running on the
///     answering node. See that type for the protocol.
///
///     <para>GH-7103: a node also says which of them it is still starting, or has queued to start. An agent in neither list
///     is one the node knows nothing about, which is how a leader learns that its start command never arrived.</para>
///
///     <para>On the wire, that part travels as extra entries of the same list, under a <c>wolverine://</c> prefix that no
///     agent has. A node before 7.5 reads the list as the agents that run, and only ever looks for the agents it asked
///     about, so it passes over these. The first of them is the prefix on its own, which tells "none" from a node that
///     does not say.</para>
/// </summary>
internal record AgentPresenceReport(Uri[] Running) : IAgentCommand, ISerializable
{
    internal const string StartingPrefix = "wolverine://starting/";

    /// <summary>
    ///     GH-7103. The queried agents that are not running yet, but whose start is under way or queued on the answering
    ///     node. Null when the node does not say, because it runs a Wolverine before 7.5.
    /// </summary>
    public Uri[]? Starting { get; init; }

    public Task<AgentCommands> ExecuteAsync(IWolverineRuntime runtime, CancellationToken cancellationToken)
    {
        return Task.FromResult(AgentCommands.Empty);
    }

    public virtual bool Equals(AgentPresenceReport? other)
        => other is not null && AgentUriSet.AreEquivalent(Running, other.Running)
                             && AgentUriSet.AreEquivalent(Starting, other.Starting);

    public override int GetHashCode() => AgentUriSet.HashOf(Running);

    public byte[] Write()
    {
        if (Starting == null) return AgentUriList.Write(Running);

        return AgentUriList.Write([
            .. Running.Select(x => x.ToString()),
            StartingPrefix,
            .. Starting.Select(x => StartingPrefix + Uri.EscapeDataString(x.ToString()))
        ]);
    }

    public static object Read(byte[] bytes)
    {
        var payload = Encoding.UTF8.GetString(bytes);
        var entries = AgentUriList.Split(payload).ToLookup(x => x.StartsWith(StartingPrefix, StringComparison.Ordinal));

        var starting = entries[true].Select(x => x[StartingPrefix.Length..]).ToArray();

        return new AgentPresenceReport(AgentUriList.Parse(entries[false].ToArray(), payload))
        {
            Starting = starting.Length == 0
                ? null
                : AgentUriList.Parse(starting.Where(x => x.Length > 0).Select(Uri.UnescapeDataString).ToArray(), payload)
        };
    }
}
