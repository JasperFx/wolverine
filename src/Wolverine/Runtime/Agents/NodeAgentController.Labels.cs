using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace Wolverine.Runtime.Agents;

public partial class NodeAgentController
{
    /// <summary>
    ///     GH-7059. The host of the marker a node publishes in its capabilities for each of its
    ///     <see cref="DurabilitySettings.NodeLabels" />: <c>wolverine://node-label/imports</c>. Like the workloads marker
    ///     (<see cref="WorkloadsMarkerHost" />) it is a marker, not an agent, so no store's node table changes, and a node
    ///     without one, such as any node of a Wolverine older than 7.5, simply has no labels.
    /// </summary>
    public const string LabelMarkerHost = "node-label";

    /// <summary>
    ///     GH-7059. A label as every node compares it: trimmed and lower case.
    /// </summary>
    public static string NormalizeLabel(string label)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(label);
        return label.Trim().ToLowerInvariant();
    }

    /// <summary>
    ///     GH-7059. The marker a node with the label <paramref name="label" /> publishes.
    /// </summary>
    public static Uri LabelMarkerFor(string label)
        => new($"{LeaderUri.Scheme}://{LabelMarkerHost}/{Uri.EscapeDataString(NormalizeLabel(label))}");

    /// <summary>
    ///     GH-7059. The labels a node carries, read from its capabilities, normalized (<see cref="NormalizeLabel" />).
    /// </summary>
    public static IReadOnlyList<string> LabelsOf(IEnumerable<Uri> capabilities)
    {
        return capabilities
            .Where(x => x.Scheme == LeaderUri.Scheme && x.Host.EqualsIgnoreCase(LabelMarkerHost))
            .Select(x => Uri.UnescapeDataString(x.AbsolutePath.Trim('/')))
            .Where(x => x.IsNotEmpty())
            .Select(NormalizeLabel)
            .Distinct()
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();
    }

    /// <summary>
    ///     GH-7059. The label markers of <paramref name="durability" />'s <see cref="DurabilitySettings.NodeLabels" />.
    /// </summary>
    internal static IEnumerable<Uri> LabelMarkersFor(DurabilitySettings durability)
    {
        return durability.NodeLabels
            .Select(NormalizeLabel)
            .Distinct()
            .Select(LabelMarkerFor);
    }

    /// <summary>
    ///     GH-7059. Agents that may only run on nodes carrying certain labels (a topology's <c>OnlyOnNodesWith()</c>, or a
    ///     pin to a label) and that no live node carrying them can run are left unassigned with
    ///     <see cref="UnplacedReason.NoNodeWithLabels" />. A parked steady state issues no commands, so say so. One line per
    ///     set of labels, latched on what is missing, so the same steady state is not logged again on every evaluation.
    /// </summary>
    internal static void WarnAboutAgentsWithNoNodeWithLabels(AssignmentGrid grid, ILogger logger, ref string lastReport)
    {
        var missing = grid.AllAgents
            .Where(x => x.UnplacedReason == UnplacedReason.NoNodeWithLabels)
            .GroupBy(x => x.RequiredNodeLabels.Join(", "))
            .OrderBy(x => x.Key, StringComparer.Ordinal)
            .ToArray();

        var report = string.Join(";", missing.Select(x => $"{x.Key}:{x.Count()}"));
        if (report == lastReport)
        {
            return;
        }

        lastReport = report;

        foreach (var group in missing)
        {
            var agents = group.ToArray();
            var sample = string.Join(", ", agents.Take(5).Select(x => x.Uri.ToString()));

            logger.LogWarning(
                "{Count} agent(s) may only run on a node labelled {Labels}, and no live node in this cluster carries those labels (Durability.NodeLabels), so they are not running anywhere. Start a node with those labels: {Sample}{More}",
                agents.Length, group.Key, sample, agents.Length > 5 ? $", and {agents.Length - 5} more" : "");
        }
    }
}
