using Wolverine.Persistence;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;

namespace Wolverine.RDBMS;

/// <summary>
///     A single-database durability agent family: one <c>wolverinedb://default</c> agent on the leader. This is the
///     design from before the 2025 durability agent overhaul, and Wolverine no longer registers a message database as
///     an agent family: the <c>wolverinedb</c> scheme belongs to <see cref="Wolverine.Persistence.MessageStoreCollection" />
///     (and <see cref="Wolverine.Persistence.Durability.MultiTenantedMessageStore" />), which build each store's agent with
///     <see cref="BuildAgent" />. Kept because it is public.
///     <para>
///         GH-6441. Who polls a store for due scheduled messages: the main store and ancillary stores from the node-wide
///         fan-out on every node (<see cref="StartScheduledJobs" />), a tenant database from its durability agent on the
///         one node it is assigned to. This family used to build an agent that always polled, which would have been a
///         second poller for the main store on the leader had anything registered it. It now builds the same agent as
///         <see cref="BuildAgent" />, so that rule lives in one place.
///     </para>
/// </summary>
public abstract partial class MessageDatabase<T> : IAgentFamily
{
    private readonly Uri _defaultAgent = new($"{PersistenceConstants.AgentScheme}://{TransportConstants.Default}");

    public string Scheme => PersistenceConstants.AgentScheme;

    /// <summary>
    ///     GH-5601: durability agents only go to nodes running the Durability workload
    /// </summary>
    public NodeWorkloads RequiredWorkload => NodeWorkloads.Durability;

    public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync()
    {
        var list = new List<Uri> { _defaultAgent };
        return new ValueTask<IReadOnlyList<Uri>>(list);
    }

    public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime runtime)
    {
        if (DurabilityAgent.SimplifyUri(uri) != _defaultAgent)
        {
            throw new ArgumentOutOfRangeException(nameof(uri));
        }

        // GH-6441: the agent BuildAgent() makes, so scheduled job polling keeps one owner per store
        var agent = (DurabilityAgent)BuildAgent(runtime);
        agent.Uri = uri;

        return new ValueTask<IAgent>(agent);
    }

    public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync()
    {
        var list = new List<Uri> { _defaultAgent };
        return new ValueTask<IReadOnlyList<Uri>>(list);
    }

    public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments)
    {
        // run on leader
        assignments.RunOnLeader(_defaultAgent);

        return ValueTask.CompletedTask;
    }
}