using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.Routing;
using Wolverine.Tracking;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.Partitioning;

/// <summary>
/// GH-6499. 7.1.0 (GH-6480's follow-up) refused a second UseSharded...() call on one global partitioned topology. A
/// CritterWatch console needs exactly that: monitored services publish straight to their own transport's slots, so the
/// console listens on the slots of several transports and runs the same handlers for all of them, while only one
/// transport is where it publishes and re-routes. <see cref="GlobalPartitionedMessageTopology.AllowListenOnlySlots"/>
/// opts in: every earlier slot set listens only, and the last one is the publish and re-route target.
/// </summary>
public class listen_only_slot_sets_6499
{
    private readonly WolverineOptions _options = new();

    // buildEndpoint() runs from the PartitionedMessageTopology constructor, ahead of any derived constructor body
    private static readonly StubTransport _transport = new();

    /// <summary>Sharded listening slots on the stub transport, standing in for one broker's UseSharded...() call</summary>
    private class StubShardedTopology(WolverineOptions options, string baseName, int count)
        : PartitionedMessageTopology(options, PartitionSlots.Five, baseName, count)
    {
        protected override Endpoint buildEndpoint(WolverineOptions options, string name)
        {
            // What a transport's ConfigureListening() does for its slots
            return new StubEndpoint(name, _transport) { IsListener = true };
        }
    }

    private class NativeAckCapableEndpoint(string queueName, StubTransport transport)
        : StubEndpoint(queueName, transport)
    {
        protected override bool supportsNativeAck => true;
    }

    private class NativeAckCapableTopology(WolverineOptions options, string baseName, int count)
        : PartitionedMessageTopology(options, PartitionSlots.Five, baseName, count)
    {
        protected override Endpoint buildEndpoint(WolverineOptions options, string name)
        {
            return new NativeAckCapableEndpoint(name, _transport) { IsListener = true };
        }
    }

    private GlobalPartitionedMessageTopology threeSlotSets(out StubShardedTopology rabbit, out StubShardedTopology asb,
        out StubShardedTopology sqs)
    {
        var topology = new GlobalPartitionedMessageTopology(_options);
        topology.Message<GlobalTestMessage>();
        topology.AllowListenOnlySlots();

        rabbit = new StubShardedTopology(_options, "rabbit-cw", 3);
        asb = new StubShardedTopology(_options, "asb-cw", 3);
        sqs = new StubShardedTopology(_options, "sqs-cw", 3);

        topology.SetExternalTopology(rabbit, "rabbit-cw");
        topology.SetExternalTopology(asb, "asb-cw");
        topology.SetExternalTopology(sqs, "sqs-cw");

        return topology;
    }

    [Fact]
    public void a_second_call_without_the_opt_in_still_throws_and_names_the_opt_in()
    {
        var topology = new GlobalPartitionedMessageTopology(_options);
        topology.SetExternalTopology(new StubShardedTopology(_options, "no-opt-in-a", 3), "no-opt-in-a");

        var ex = Should.Throw<InvalidOperationException>(() =>
            topology.SetExternalTopology(new StubShardedTopology(_options, "no-opt-in-b", 3), "no-opt-in-b"));

        ex.Message.ShouldContain(nameof(GlobalPartitionedMessageTopology.AllowListenOnlySlots) + "()");
        ex.Message.ShouldContain("before the second UseSharded...() call");
    }

    [Fact]
    public void the_opt_in_has_to_come_before_the_second_call()
    {
        var topology = new GlobalPartitionedMessageTopology(_options);
        topology.SetExternalTopology(new StubShardedTopology(_options, "late-a", 3), "late-a");

        Should.Throw<InvalidOperationException>(() =>
            topology.SetExternalTopology(new StubShardedTopology(_options, "late-b", 3), "late-b"));

        // Opting in afterward lets the next call through; the refused one never became a slot set
        topology.AllowListenOnlySlots();
        var next = new StubShardedTopology(_options, "late-c", 3);
        topology.SetExternalTopology(next, "late-c");

        topology.ExternalTopology.ShouldBeSameAs(next);
        topology.ListenOnlyTopologies.Count.ShouldBe(1);
    }

    [Fact]
    public void the_last_call_is_the_publish_target_and_the_earlier_ones_listen_only()
    {
        var topology = threeSlotSets(out var rabbit, out var asb, out var sqs);

        topology.ExternalTopology.ShouldBeSameAs(sqs);
        topology.ListenOnlyTopologies.ShouldBe([rabbit, asb]);

        rabbit.Slots.ShouldAllBe(x => x.IsListenOnlyGlobalPartitionSlot);
        asb.Slots.ShouldAllBe(x => x.IsListenOnlyGlobalPartitionSlot);
        sqs.Slots.ShouldAllBe(x => !x.IsListenOnlyGlobalPartitionSlot);
    }

    [Fact]
    public void every_slot_set_listens_with_exclusive_scope_bridged_into_the_same_companion_queues()
    {
        var topology = threeSlotSets(out var rabbit, out var asb, out var sqs);

        var companions = topology.LocalTopology.ShouldNotBeNull().Slots;
        companions.Count.ShouldBe(3);

        foreach (var set in new[] { rabbit, asb, sqs })
        {
            for (var i = 0; i < set.Slots.Count; i++)
            {
                var slot = set.Slots[i];
                slot.IsListener.ShouldBeTrue();
                slot.ListenerScope.ShouldBe(ListenerScope.Exclusive);
                slot.UsedInShardedTopology.ShouldBeTrue();
                slot.Mode.ShouldBe(EndpointMode.Durable);

                // Slot i of every transport runs in partition i
                slot.GlobalPartitionLocalQueueUri.ShouldBe(companions[i].Uri);
            }
        }

        topology.AssertValidity();
    }

    [Fact]
    public void mode_reaches_the_listen_only_slots_whichever_order_it_is_called_in()
    {
        var topology = threeSlotSets(out var rabbit, out var asb, out var sqs);
        topology.Mode(EndpointMode.BufferedInMemory);

        rabbit.Slots.Concat(asb.Slots).Concat(sqs.Slots).ShouldAllBe(x => x.Mode == EndpointMode.BufferedInMemory);
    }

    [Fact]
    public void the_handlers_run_on_the_listen_only_slots_too()
    {
        var topology = threeSlotSets(out var rabbit, out _, out _);
        IPartitionedTopology partitioned = topology;

        partitioned.ExecutesAt(rabbit.Slots[0]).ShouldBeTrue();
        partitioned.ExecutesAt(topology.LocalTopology!.Slots[0]).ShouldBeTrue();
        partitioned.ExecutesAt(new StubEndpoint("not-a-slot", _transport)).ShouldBeFalse();
    }

    [Fact]
    public void publishing_and_re_routing_go_only_to_the_last_slot_set()
    {
        // The interceptor's re-route publishes through the same route, so this is where both are decided
        var topology = threeSlotSets(out var rabbit, out var asb, out var sqs);

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(_options);

        WolverineSystemPart.WithinDescription = true;
        try
        {
            topology.TryMatch(typeof(GlobalTestMessage), runtime, out var route).ShouldBeTrue();

            var description = route.ShouldBeOfType<GlobalPartitionedRoute>().Describe();
            description.Endpoint.ShouldBe(sqs.Uri);
            description.Partitions.Select(x => x.Endpoint).ShouldBe(sqs.Slots.Select(x => x.Uri));

            var listenOnly = rabbit.Slots.Concat(asb.Slots).Select(x => x.Uri).ToArray();
            description.Partitions.ShouldAllBe(x => !listenOnly.Contains(x.Endpoint));
        }
        finally
        {
            WolverineSystemPart.WithinDescription = false;
        }
    }

    [Fact]
    public void a_slot_count_mismatch_is_refused()
    {
        var topology = new GlobalPartitionedMessageTopology(_options);
        topology.AllowListenOnlySlots();
        var first = new StubShardedTopology(_options, "count-a", 3);
        topology.SetExternalTopology(first, "count-a");

        var ex = Should.Throw<InvalidOperationException>(() =>
            topology.SetExternalTopology(new StubShardedTopology(_options, "count-b", 4), "count-b"));

        ex.Message.ShouldContain("same number of slots");
        ex.Message.ShouldContain("has 3 slots");
        ex.Message.ShouldContain("has 4");

        topology.ExternalTopology.ShouldBeSameAs(first);
        topology.ListenOnlyTopologies.ShouldBeEmpty();
    }

    [Fact]
    public void the_same_slot_set_twice_is_refused()
    {
        var topology = new GlobalPartitionedMessageTopology(_options);
        topology.AllowListenOnlySlots();
        topology.SetExternalTopology(new StubShardedTopology(_options, "twice", 3), "twice");

        var ex = Should.Throw<InvalidOperationException>(() =>
            topology.SetExternalTopology(new StubShardedTopology(_options, "twice", 3), "twice"));

        ex.Message.ShouldContain("already one of this global partitioned topology's slots");
    }

    [Fact]
    public void a_single_slot_set_with_the_opt_in_behaves_as_before()
    {
        var topology = new GlobalPartitionedMessageTopology(_options);
        topology.Message<GlobalTestMessage>();
        topology.AllowListenOnlySlots();

        var only = new StubShardedTopology(_options, "only-one", 3);
        topology.SetExternalTopology(only, "only-one");

        topology.ExternalTopology.ShouldBeSameAs(only);
        topology.ListenOnlyTopologies.ShouldBeEmpty();
        only.Slots.ShouldAllBe(x => !x.IsListenOnlyGlobalPartitionSlot && x.GlobalPartitionLocalQueueUri != null);
        topology.AssertValidity();
    }

    /// <summary>Slots registered on the host's own stub transport, so a running host knows them as endpoints</summary>
    private class HostStubShardedTopology(WolverineOptions options, string baseName, int count)
        : PartitionedMessageTopology(options, PartitionSlots.Five, baseName, count)
    {
        protected override Endpoint buildEndpoint(WolverineOptions options, string name)
        {
            var endpoint = options.Transports.GetOrCreate<StubTransport>().Endpoints[name];
            endpoint.IsListener = true;
            return endpoint;
        }
    }

    [Fact]
    public async Task a_running_host_publishes_only_to_the_last_set_and_the_companion_queue_answers_to_it()
    {
        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();
                opts.MessagePartitioning.ByMessage<GlobalTestMessage>(x => x.Id);

                opts.MessagePartitioning.GlobalPartitioned(topology =>
                {
                    topology.Message<GlobalTestMessage>();
                    topology.Mode(EndpointMode.BufferedInMemory);
                    topology.AllowListenOnlySlots();
                    topology.SetExternalTopology(o => new HostStubShardedTopology(o, "host-listen", 3), "host-listen");
                    topology.SetExternalTopology(o => new HostStubShardedTopology(o, "host-target", 3), "host-target");
                });
            }).StartAsync(TestContext.Current.CancellationToken);

        var runtime = host.GetRuntime();
        var topology = runtime.Options.MessagePartitioning.GlobalPartitionedTopologies.Single();
        var target = topology.ExternalTopology!.Slots.Select(x => x.Uri).ToArray();
        var listenOnly = topology.ListenOnlyTopologies.Single().Slots.Select(x => x.Uri).ToArray();

        var bus = host.MessageBus();
        for (var i = 0; i < 30; i++)
        {
            var envelopes = bus.PreviewSubscriptions(new GlobalTestMessage("group-" + i));
            envelopes.ShouldNotBeEmpty();
            foreach (var envelope in envelopes)
            {
                // Either the publish target's slot or, when this node owns it, its companion queue -- never a
                // listen-only slot
                listenOnly.ShouldNotContain(envelope.Destination!);
                (target.Contains(envelope.Destination!) || envelope.Destination!.Scheme == "local").ShouldBeTrue();
            }
        }

        // GH-4700's ownership question for a companion queue: with several sets bridged into it, the publish
        // target's slot answers, since that is where this application sends the partition's messages
        for (var i = 0; i < 3; i++)
        {
            runtime.Endpoints.GlobalPartitionSlotFor(topology.LocalTopology!.Slots[i].Uri).ShouldBe(target[i]);
        }
    }

    [Fact]
    public void native_ack_listen_only_slots_settle_their_own_deliveries()
    {
        // ProcessInParallelWithNativeAcks() has no companion queue to bridge into, so each listen-only slot shards by
        // group id and settles its own deliveries right there, as the publish target's slots do
        var topology = new GlobalPartitionedMessageTopology(_options);
        topology.Message<GlobalTestMessage>();
        topology.AllowListenOnlySlots();
        topology.ProcessInParallelWithNativeAcks();

        var listenOnly = new NativeAckCapableTopology(_options, "na-listen", 3);
        var target = new NativeAckCapableTopology(_options, "na-target", 3);
        topology.SetExternalTopology(listenOnly, "na-listen");
        topology.SetExternalTopology(target, "na-target");

        topology.LocalTopology.ShouldBeNull();
        foreach (var slot in listenOnly.Slots.Concat(target.Slots))
        {
            slot.Mode.ShouldBe(EndpointMode.NativeAck);
            slot.ListenerScope.ShouldBe(ListenerScope.Exclusive);
            slot.GlobalPartitionLocalQueueUri.ShouldBeNull();
            ((IPartitionedTopology)topology).ExecutesAt(slot).ShouldBeTrue();
        }

        topology.ExternalTopology.ShouldBeSameAs(target);
        topology.AssertValidity();

        Should.Throw<InvalidOperationException>(() =>
            topology.SetExternalTopology(new NativeAckCapableTopology(_options, "na-short", 2), "na-short"));
    }

    [Fact]
    public void native_acks_declared_after_the_slot_sets_unwires_every_bridge()
    {
        var topology = new GlobalPartitionedMessageTopology(_options);
        topology.Message<GlobalTestMessage>();
        topology.AllowListenOnlySlots();

        var listenOnly = new NativeAckCapableTopology(_options, "na-late-listen", 3);
        var target = new NativeAckCapableTopology(_options, "na-late-target", 3);
        topology.SetExternalTopology(listenOnly, "na-late-listen");
        topology.SetExternalTopology(target, "na-late-target");

        topology.ProcessInParallelWithNativeAcks();

        foreach (var slot in listenOnly.Slots.Concat(target.Slots))
        {
            slot.Mode.ShouldBe(EndpointMode.NativeAck);
            slot.GlobalPartitionLocalQueueUri.ShouldBeNull();
        }

        topology.AssertValidity();
    }
}
