using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime.Partitioning;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.Partitioning;

/// <summary>
/// GH-6480 follow-up. Every UseSharded...() extension hands its slots to SetExternalTopology, which used to replace
/// whatever an earlier call had set. A second call on one topology therefore moved every published and re-routed
/// message to the last-declared transport, while the first transport's slots went on listening for traffic nothing
/// sent. It is now a configuration error that names both transports and the supported shape.
/// </summary>
public class one_slot_transport_per_global_topology_6480
{
    private readonly WolverineOptions _options = new();

    /// <summary>Sharded slots on the stub transport, standing in for a second broker</summary>
    private class StubShardedTopology(WolverineOptions options, string baseName, int count)
        : PartitionedMessageTopology(options, PartitionSlots.Five, baseName, count)
    {
        protected override Endpoint buildEndpoint(WolverineOptions options, string name)
        {
            return new StubEndpoint(name, options.Transports.GetOrCreate<StubTransport>());
        }
    }

    [Fact]
    public void a_second_slot_transport_on_one_topology_throws_naming_both()
    {
        var topology = new GlobalPartitionedMessageTopology(_options);
        topology.SetExternalTopology(opts => new LocalPartitionedMessageTopology(opts, "orders", 3), "orders");

        var ex = Should.Throw<InvalidOperationException>(() =>
            topology.SetExternalTopology(opts => new StubShardedTopology(opts, "orders", 3), "orders"));

        ex.Message.ShouldContain("Local (In Memory)");
        ex.Message.ShouldContain("Stub transport");
        ex.Message.ShouldContain("GlobalPartitioned()");
        ex.Message.ShouldContain("HandledBy()");

        // GH-6499. The opt-in for listening on more than one transport's slots
        ex.Message.ShouldContain(nameof(GlobalPartitionedMessageTopology.AllowListenOnlySlots) + "()");
    }

    [Fact]
    public void the_first_slot_transport_is_kept()
    {
        var topology = new GlobalPartitionedMessageTopology(_options);
        var first = new LocalPartitionedMessageTopology(_options, "keep", 3);
        topology.SetExternalTopology(first, "keep");

        Should.Throw<InvalidOperationException>(() =>
            topology.SetExternalTopology(new StubShardedTopology(_options, "keep", 3), "keep"));

        topology.ExternalTopology.ShouldBeSameAs(first);
    }

    [Fact]
    public void the_same_transport_twice_is_refused_too()
    {
        // Two calls for one transport replaced each other exactly the same way
        var topology = new GlobalPartitionedMessageTopology(_options);
        topology.SetExternalTopology(new LocalPartitionedMessageTopology(_options, "first", 3), "first");

        Should.Throw<InvalidOperationException>(() =>
            topology.SetExternalTopology(new LocalPartitionedMessageTopology(_options, "second", 3), "second"));
    }

    [Fact]
    public void one_topology_per_transport_is_the_supported_shape()
    {
        var rules = _options.MessagePartitioning;

        rules.GlobalPartitioned(topology =>
        {
            topology.Message<GlobalTestMessage>();
            topology.SetExternalTopology(opts => new LocalPartitionedMessageTopology(opts, "local-slots", 3), "local-slots");
        });

        rules.GlobalPartitioned(topology =>
        {
            topology.Message<GlobalTestMessage>();
            topology.SetExternalTopology(opts => new StubShardedTopology(opts, "stub-slots", 3), "stub-slots");
        });

        rules.GlobalPartitionedTopologies.Count.ShouldBe(2);
    }
}
