using Microsoft.Extensions.Hosting;
using Wolverine.Persistence.Durability;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;

namespace Wolverine.ComplianceTests;

/// <summary>
/// GH-6441. Counts the scheduled job pollers a host is running for each of its relational message stores. A poller is
/// a <c>DurabilityAgent</c> whose scheduled job timer is running, and there are only two places one can live: the
/// node-wide scheduled job fan-out (<c>WolverineRuntime.DurableScheduledJobs</c>) and the agents this node runs for
/// the cluster (<c>NodeAgentController.Agents</c>). Both are walked, composites included
/// </summary>
public static class ScheduledJobPollers
{
    public static IReadOnlyDictionary<Uri, int> CountByStore(IHost host)
    {
        var runtime = (WolverineRuntime)host.GetRuntime();
        var agents = new List<IAgent>();

        void walk(IAgent? agent)
        {
            switch (agent)
            {
                case null:
                    return;
                case CompositeAgent composite:
                    foreach (var inner in composite.InnerAgents) walk(inner);
                    return;
                default:
                    agents.Add(agent);
                    return;
            }
        }

        walk(runtime.DurableScheduledJobs);
        if (runtime.NodeController != null)
        {
            foreach (var agent in runtime.NodeController.Agents.Values) walk(agent);
        }

        return agents.OfType<DurabilityAgent>()
            .Where(x => x.PollsScheduledJobs)
            .GroupBy(x => x.Database.Uri)
            .ToDictionary(x => x.Key, x => x.Count());
    }

    /// <summary>
    /// Every relational store the host knows, by role: the main store, ancillary stores and tenant databases
    /// </summary>
    public static async Task<IReadOnlyList<IMessageDatabase>> StoresAsync(IHost host)
    {
        var stores = await host.GetRuntime().Stores.FindAllAsync();
        return stores.OfType<IMessageDatabase>().ToList();
    }

    public static int For(this IReadOnlyDictionary<Uri, int> counts, IMessageStore store) =>
        counts.TryGetValue(store.Uri, out var count) ? count : 0;
}
