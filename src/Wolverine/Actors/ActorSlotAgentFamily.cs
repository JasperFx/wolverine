using System.Collections.Concurrent;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255 / decision A. One <c>actors://{topology}/{slot}</c> agent per slot of the actor topology, not one per
///     actor, so the leader's work grows with the slot count rather than the actor count. The node running a slot's
///     agent owns every actor in that slot.
/// </summary>
internal sealed class ActorSlotAgentFamily : IStaticAgentFamily
{
    public const string SchemeName = "actors";

    private readonly IWolverineRuntime _runtime;
    private readonly ConcurrentDictionary<Uri, ActorSlotAgent> _agents = new();

    public ActorSlotAgentFamily(IWolverineRuntime runtime)
    {
        _runtime = runtime;
    }

    public string Scheme => SchemeName;

    private ActorRuntime? actors => (_runtime as WolverineRuntime)?.Actors;

    public ValueTask<IReadOnlyList<Uri>> AllKnownAgentsAsync()
    {
        var uris = actors?.AllSlots().Select(x => x.AgentUri).ToArray() ?? [];
        return ValueTask.FromResult<IReadOnlyList<Uri>>(uris);
    }

    public ValueTask<IAgent> BuildAgentAsync(Uri uri, IWolverineRuntime wolverineRuntime)
    {
        var slot = actors?.AllSlots().FirstOrDefault(x => x.AgentUri == uri)
                   ?? throw new InvalidAgentException($"'{uri}' is not a known actor slot");

        var agent = _agents.GetOrAdd(uri, _ => new ActorSlotAgent(slot, _runtime));
        return ValueTask.FromResult<IAgent>(agent);
    }

    public ValueTask<IReadOnlyList<Uri>> SupportedAgentsAsync() => AllKnownAgentsAsync();

    public ValueTask EvaluateAssignmentsAsync(AssignmentGrid assignments)
    {
        assignments.DistributeEvenly(SchemeName);
        return ValueTask.CompletedTask;
    }
}

/// <summary>
///     GH-6255. Owns one actor slot on this node: listens to the slot's endpoint, keeps the slot's actors in memory,
///     and on stop drains the slot before forgetting them (decision C3)
/// </summary>
internal sealed class ActorSlotAgent : IAgent
{
    private readonly ActorSlot _slot;
    private readonly IWolverineRuntime _runtime;

    public ActorSlotAgent(ActorSlot slot, IWolverineRuntime runtime)
    {
        _slot = slot;
        _runtime = runtime;
        Uri = slot.AgentUri;
    }

    public Uri Uri { get; }

    public AgentStatus Status { get; private set; } = AgentStatus.Stopped;

    public string Description =>
        $"Actor slot {_slot.Index} of the '{_slot.Topology.Name}' actor topology ({_slot.Endpoint.Uri}): this node owns every actor placed in the slot, keeps them in memory and runs each one's mailbox.";

    internal ActorSlot Slot => _slot;

    private ActorRuntime actors => ((WolverineRuntime)_runtime).Actors!;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Anything still in memory from an earlier ownership of this slot is stale by now
        _slot.DropAll();

        await actors.StartSlotListenerAsync(_slot, cancellationToken);
        Status = AgentStatus.Running;

        _runtime.Logger.LogInformation("Started actor slot {Slot} on node {Node}", Uri,
            _runtime.Options.Durability.AssignedNodeNumber);
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        // 1. stop taking messages, 2. wait for the running handlers up to the drain timeout. A handler that outlives the
        // timeout fails the version check when it writes, and its message is retried on the slot's next owner
        await actors.StopSlotListenerAsync(_slot, cancellationToken);

        // 3. forget every actor, 4. report the slot stopped
        _slot.DropAll();
        Status = AgentStatus.Stopped;

        _runtime.Logger.LogInformation("Stopped actor slot {Slot} on node {Node}", Uri,
            _runtime.Options.Durability.AssignedNodeNumber);
    }

    public Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context,
        CancellationToken cancellationToken = default)
    {
        if (Status != AgentStatus.Running)
        {
            return Task.FromResult(HealthCheckResult.Unhealthy($"Actor slot {Uri} is {Status}"));
        }

        var listener = _runtime.Endpoints.FindListeningAgent(_slot.Endpoint.Uri);
        return Task.FromResult(listener?.Status switch
        {
            ListeningStatus.TooBusy => HealthCheckResult.Degraded($"Actor slot {Uri} is too busy"),
            ListeningStatus.GloballyLatched => HealthCheckResult.Unhealthy($"Actor slot {Uri} is latched"),
            _ => HealthCheckResult.Healthy()
        });
    }
}
