using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.HealthChecks;

/// <summary>
/// GH-7027. Reports whether every slot of the application's global partitioned topologies, the sharded slots of
/// <c>UseActors(x =&gt; x.GlobalPartitioned(...))</c> included, has an owner somewhere in the cluster.
///
/// A slot nobody owns yet has no listener on any node, so <see cref="WolverineListenerHealthCheck"/> has nothing to
/// see. A message for one of its groups (or one of its actors) waits until the leader assigns the slot, which on a
/// fresh cluster is several seconds after the first node starts.
///
/// Status mapping:
/// <list type="bullet">
///   <item><description><c>Healthy</c> — every slot has an owner, or the application has no global partitioned topology.</description></item>
///   <item><description>The registered failure status (<c>Unhealthy</c> by default) — at least one slot has no owner yet,
///   or the runtime has not started, or the node assignments could not be read. The <c>unowned</c> data entry names each
///   slot without an owner.</description></item>
/// </list>
///
/// Under <c>DurabilityMode.Balanced</c> a slot is owned when this node runs its exclusive listener, or a live node's
/// persisted agent assignments include it, so each run reads the node assignments from the message store. Under
/// <c>DurabilityMode.Solo</c> the one node owns every slot as soon as it has started.
/// </summary>
public sealed class WolverineGlobalPartitionHealthCheck : IHealthCheck
{
    private readonly IWolverineRuntime _runtime;
    private IReadOnlyList<Endpoint>? _slots;

    public WolverineGlobalPartitionHealthCheck(IWolverineRuntime runtime)
    {
        _runtime = runtime;
    }

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        try
        {
            _runtime.AssertHasStarted();
        }
        catch (WolverineHasNotStartedException ex)
        {
            return new HealthCheckResult(context.Registration.FailureStatus,
                description: "Wolverine runtime has not finished starting yet.", exception: ex);
        }

        IReadOnlyList<GlobalPartitionSlotOwner> owners;
        try
        {
            _slots ??= GlobalPartitionSlotOwnership.Slots(_runtime);
            owners = await GlobalPartitionSlotOwnership.FindAsync(_runtime, _slots, cancellationToken);
        }
        catch (Exception ex)
        {
            return new HealthCheckResult(context.Registration.FailureStatus,
                description: "Could not determine the owners of the Wolverine global partition slots.", exception: ex);
        }

        var unowned = owners.Where(x => x.OwnerNodeNumber == null).Select(x => x.Slot.ToString()).ToList();
        var data = new Dictionary<string, object>
        {
            ["slotCount"] = owners.Count,
            ["owned"] = owners.Count - unowned.Count,
            ["unowned"] = unowned,
            ["owners"] = owners.Where(x => x.OwnerNodeNumber != null)
                .ToDictionary(x => x.Slot.ToString(), x => (object)x.OwnerNodeNumber!.Value)
        };

        if (owners.Count == 0)
        {
            return HealthCheckResult.Healthy("The application has no Wolverine global partitioned topology.", data);
        }

        if (unowned.Count > 0)
        {
            return new HealthCheckResult(context.Registration.FailureStatus,
                description:
                $"{unowned.Count} of {owners.Count} Wolverine global partition slot(s) have no owner in the cluster yet: {string.Join(", ", unowned)}.",
                data: data);
        }

        return HealthCheckResult.Healthy($"Every one of the {owners.Count} Wolverine global partition slot(s) has an owner.",
            data);
    }
}
