using System.Diagnostics.Metrics;

namespace Wolverine.Runtime.Agents;

/// <summary>
///     marten#6420. Publishes how many agents have no node, and why, as an OpenTelemetry gauge. Only the leader knows, so
///     only the leader reports it. An agent is never a tag: there is one for each projection of each tenant.
/// </summary>
internal class UnplacedAgentMetrics
{
    private readonly string _serviceName;
    private readonly Func<AssignmentGrid?> _leadersGrid;

    // Held so the meter keeps the instrument alive for the life of the runtime
    private readonly ObservableGauge<int> _unplaced;

    // What was reported before is reported as zero from then on. A series that just ends looks to whoever scales on it
    // like the last value it had
    private readonly HashSet<(string Scheme, string Reason)> _reported = [];
    private readonly object _lock = new();

    /// <param name="leadersGrid">The last evaluation when this node is the leader, otherwise null</param>
    public UnplacedAgentMetrics(Meter meter, string serviceName, Func<AssignmentGrid?> leadersGrid)
    {
        _serviceName = serviceName;
        _leadersGrid = leadersGrid;
        _unplaced = meter.CreateObservableGauge(MetricsConstants.AgentsUnplaced, observe, MetricsConstants.Agents,
            "Agents that are not assigned to any node, by the reason why");
    }

    private IEnumerable<Measurement<int>> observe()
    {
        lock (_lock)
        {
            if (_leadersGrid() is not { } grid)
            {
                _reported.Clear();
                return [];
            }

            var counts = grid.AllAgents
                .Where(x => x.AssignedNode == null)
                .GroupBy(x => (x.Uri.Scheme, Reason: x.UnplacedReason?.ToString() ?? "Unknown"))
                .ToDictionary(x => x.Key, x => x.Count());

            _reported.UnionWith(counts.Keys);

            return _reported.Select(x => new Measurement<int>(counts.GetValueOrDefault(x),
                new KeyValuePair<string, object?>(MetricsConstants.SourceKey, _serviceName),
                new KeyValuePair<string, object?>(MetricsConstants.AgentSchemeKey, x.Scheme),
                new KeyValuePair<string, object?>(MetricsConstants.UnplacedReasonKey, x.Reason))).ToArray();
        }
    }
}
