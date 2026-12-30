using System.Collections.Concurrent;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    // GH-7103. The batches of starts this node has received and not finished. Batches run one at a time and start only
    // MaxAgentStartParallelism agents at once, so most of what a node was told to start is not in _startingAgents yet
    private readonly ConcurrentDictionary<ExpectedStarts, byte> _expectedStarts = new();

    /// <summary>
    ///     GH-7103. This node has been told to start these agents and gets to it, until the result is disposed.
    /// </summary>
    /// <param name="agentUris"></param>
    /// <param name="asOfSequence">
    ///     The command sequence as of which the batch was accepted. An agent with a later stop is skipped when its turn
    ///     comes (see <see cref="StartAgentGuardedAsync" />), so it is not on its way any more. Null when the batch does not
    ///     do that.
    /// </param>
    internal IDisposable ExpectStarts(Uri[] agentUris, long? asOfSequence = null)
    {
        var expected = new ExpectedStarts(this, agentUris, asOfSequence ?? long.MaxValue);
        _expectedStarts[expected] = default;
        return expected;
    }

    /// <summary>
    ///     GH-7103. Which of these agents this node is starting, or has queued to start. A start that is overdue (GH-6929)
    ///     counts, because it may still return: it stays in <see cref="_startingAgents" /> until it does. One that a later
    ///     stop has revoked does not, because it reverts itself.
    /// </summary>
    internal Uri[] StartsUnderWay(Uri[] agentUris)
    {
        // Queued first, for the same reason as in QueryAgentPresence: from there an agent goes to being started
        var underWay = _expectedStarts.Keys
            .SelectMany(batch => batch.AgentUris.Where(uri => !isRevokedSince(uri, batch.Sequence)))
            .ToHashSet();

        return agentUris
            .Where(uri => underWay.Contains(uri) ||
                          (_startingAgents.TryGetValue(uri, out var startedAt) && !isRevokedSince(uri, startedAt)))
            .ToArray();
    }

    private sealed class ExpectedStarts(NodeAgentController parent, Uri[] agentUris, long sequence) : IDisposable
    {
        public Uri[] AgentUris { get; } = agentUris;
        public long Sequence { get; } = sequence;

        public void Dispose() => parent._expectedStarts.TryRemove(this, out _);
    }
}
