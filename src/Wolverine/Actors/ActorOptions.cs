using JasperFx.Core;
using Wolverine.Configuration;
using Wolverine.Runtime.Partitioning;

namespace Wolverine.Actors;

/// <summary>
///     GH-6255. Configures actors: the slot topology the actors are placed on, and how many actors one slot runs at
///     the same time. Passed to <c>opts.UseActors(...)</c>.
/// </summary>
public sealed class ActorOptions
{
    private readonly WolverineOptions _parent;
    private ActorTopology? _topology;

    internal ActorOptions(WolverineOptions parent)
    {
        _parent = parent;
    }

    internal WolverineOptions Parent => _parent;

    /// <summary>
    ///     How many actors one slot may run at the same time. Each actor still processes its own messages strictly one
    ///     at a time; this caps how many different actors in a slot are busy at once, so thousands of busy actors in
    ///     one slot do not mean thousands of handlers hitting the database together. Default 50.
    /// </summary>
    public int MaxConcurrentActorsPerSlot { get; set; } = 50;

    /// <summary>
    ///     Place actors on this sharded topology: each of its endpoints is one slot, owned by one node of the cluster
    ///     at a time through an <c>actors://</c> agent. Transport packages add shorthands, such as
    ///     <c>UseShardedPostgresqlQueues()</c>. The slot endpoints are always durable.
    /// </summary>
    public ActorOptions UseShardedTopology(Func<WolverineOptions, PartitionedMessageTopology> topology)
    {
        ArgumentNullException.ThrowIfNull(topology);
        if (_topology != null)
        {
            throw new InvalidOperationException("The actor slot topology has already been configured");
        }

        var built = topology(_parent);
        _topology = new ActorTopology(this, built);
        return this;
    }

    internal ActorTopology? Topology => _topology;

    internal IEnumerable<ActorTopology> AllTopologies()
    {
        if (_topology != null) yield return _topology;
    }
}

/// <summary>
///     The slots one set of actors is placed on: one endpoint, and one <c>actors://</c> agent, per slot
/// </summary>
internal sealed class ActorTopology
{
    private readonly ActorOptions _options;

    public ActorTopology(ActorOptions options, PartitionedMessageTopology inner)
    {
        _options = options;
        Inner = inner;

        // actors://{base name}/{slot} -- the topology Uri is shard://{scheme}/{base name}
        Name = inner.Uri.Segments.Last().Trim('/').ToLowerInvariant();

        Slots = inner.Slots.Select((endpoint, index) => new ActorSlot(this, endpoint, index)).ToArray();

        foreach (var slot in Slots)
        {
            var endpoint = slot.Endpoint;
            endpoint.ActorSlot = slot;
            endpoint.IsListener = true;
            endpoint.ListenerScope = ListenerScope.Exclusive;
            endpoint.Mode = EndpointMode.Durable;
        }
    }

    public string Name { get; }

    public PartitionedMessageTopology Inner { get; }

    public ActorSlot[] Slots { get; }

    public int MaxConcurrentActorsPerSlot => _options.MaxConcurrentActorsPerSlot;

    public Uri AgentUriFor(int slot) => new($"{ActorSlotAgentFamily.SchemeName}://{Name}/{slot}");

    public ActorSlot SlotFor(string placementKey)
    {
        return Slots[ActorIdentity.SlotFor(ActorIdentity.PlacementHash(placementKey), Slots.Length)];
    }
}
