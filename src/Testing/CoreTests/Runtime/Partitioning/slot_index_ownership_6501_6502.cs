using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Runtime.Partitioning;
using Wolverine.Runtime.WorkerQueues;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Transports.Stub;
using Xunit;

namespace CoreTests.Runtime.Partitioning;

/// <summary>
/// GH-6501. With listen-only slot sets (GH-6499), each transport's slot i used to be an exclusive listener of its own,
/// so the leader could hand RabbitMQ's slot 2 and SQS's slot 2 to different nodes, and a group arriving on both ran on
/// two nodes at once. Ownership is now per slot INDEX: only the publish target's slots have exclusive-listener agents,
/// and each one starts and stops the listen-only slots with its index on the same node.
///
/// GH-6502. The companion queue's slot address -- what GH-4777's drain-on-handoff releases -- was stamped by whichever
/// bridged slot's listener started last. It is now always the publish target's slot, with every listen-only slot's
/// address released beside it.
/// </summary>
public class slot_index_ownership_6501_6502
{
    // buildEndpoint() runs from the PartitionedMessageTopology constructor, ahead of any derived constructor body
    private static readonly StubTransport _transport = new();

    private class StubShardedTopology(WolverineOptions options, string baseName, int count)
        : PartitionedMessageTopology(options, PartitionSlots.Five, baseName, count)
    {
        protected override Endpoint buildEndpoint(WolverineOptions options, string name)
        {
            return new StubEndpoint(name, _transport) { IsListener = true };
        }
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
    public void slot_i_of_every_listen_only_set_follows_slot_i_of_the_publish_target()
    {
        var options = new WolverineOptions();
        var topology = new GlobalPartitionedMessageTopology(options);
        topology.AllowListenOnlySlots();

        var rabbit = new StubShardedTopology(options, "own-rabbit", 3);
        var asb = new StubShardedTopology(options, "own-asb", 3);
        var sqs = new StubShardedTopology(options, "own-sqs", 3);
        topology.SetExternalTopology(rabbit, "own-rabbit");
        topology.SetExternalTopology(asb, "own-asb");
        topology.SetExternalTopology(sqs, "own-sqs");

        for (var i = 0; i < 3; i++)
        {
            rabbit.Slots[i].PublishTargetSlot.ShouldBeSameAs(sqs.Slots[i]);
            asb.Slots[i].PublishTargetSlot.ShouldBeSameAs(sqs.Slots[i]);
            sqs.Slots[i].PublishTargetSlot.ShouldBeNull();
            sqs.Slots[i].ListenOnlySlots.ShouldBe([rabbit.Slots[i], asb.Slots[i]]);

            // The earlier publish targets gave their followers up when they became listen-only themselves
            rabbit.Slots[i].ListenOnlySlots.ShouldBeEmpty();
            asb.Slots[i].ListenOnlySlots.ShouldBeEmpty();
        }
    }

    [Fact]
    public void a_single_slot_set_has_no_followers()
    {
        var options = new WolverineOptions();
        var topology = new GlobalPartitionedMessageTopology(options);
        topology.AllowListenOnlySlots();

        var only = new StubShardedTopology(options, "own-only", 3);
        topology.SetExternalTopology(only, "own-only");

        only.Slots.ShouldAllBe(x => x.PublishTargetSlot == null && x.ListenOnlySlots.Count == 0);
    }

    private static Task<IHost> startHostAsync(bool listenOnly) => Host.CreateDefaultBuilder()
        .UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Discovery.DisableConventionalDiscovery();

            opts.MessagePartitioning.GlobalPartitioned(topology =>
            {
                topology.Message<GlobalTestMessage>();
                topology.Mode(EndpointMode.BufferedInMemory);
                if (listenOnly)
                {
                    topology.AllowListenOnlySlots();
                    topology.SetExternalTopology(o => new HostStubShardedTopology(o, "agents-listen", 3), "agents-listen");
                }

                topology.SetExternalTopology(o => new HostStubShardedTopology(o, "agents-target", 3), "agents-target");
            });
        }).StartAsync(TestContext.Current.CancellationToken);

    [Fact]
    public async Task only_the_publish_targets_slots_get_exclusive_listener_agents()
    {
        using var host = await startHostAsync(listenOnly: true);
        var runtime = host.GetRuntime();
        var topology = runtime.Options.MessagePartitioning.GlobalPartitionedTopologies.Single();

        var target = topology.ExternalTopology!.Slots;
        var listenOnly = topology.ListenOnlyTopologies.Single().Slots;

        var exclusive = runtime.Endpoints.ExclusiveListeners();
        foreach (var slot in target) exclusive.ShouldContain(slot);
        foreach (var slot in listenOnly) exclusive.ShouldNotContain(slot);

        // One agent per slot INDEX, so the leader can only ever hand slot i of every transport to one node
        var family = new ExclusiveListenerFamily(runtime);
        var agents = await family.AllKnownAgentsAsync();
        foreach (var slot in target) agents.ShouldContain(ExclusiveListenerAgent.AgentUriFor(slot));
        foreach (var slot in listenOnly) agents.ShouldNotContain(ExclusiveListenerAgent.AgentUriFor(slot));
    }

    [Fact]
    public async Task a_single_slot_set_still_has_an_agent_per_slot()
    {
        using var host = await startHostAsync(listenOnly: false);
        var runtime = host.GetRuntime();
        var target = runtime.Options.MessagePartitioning.GlobalPartitionedTopologies.Single().ExternalTopology!.Slots;

        var agents = await new ExclusiveListenerFamily(runtime).AllKnownAgentsAsync();
        foreach (var slot in target) agents.ShouldContain(ExclusiveListenerAgent.AgentUriFor(slot));
    }

    [Fact]
    public async Task the_slot_agent_starts_its_listen_only_slots_after_it_and_stops_them_before_it()
    {
        var options = new WolverineOptions();
        var topology = new GlobalPartitionedMessageTopology(options);
        topology.AllowListenOnlySlots();

        var rabbit = new StubShardedTopology(options, "order-rabbit", 2);
        var sqs = new StubShardedTopology(options, "order-sqs", 2);
        topology.SetExternalTopology(rabbit, "order-rabbit");
        topology.SetExternalTopology(sqs, "order-sqs");

        var calls = new List<string>();
        var endpoints = Substitute.For<IEndpointCollection>();
        endpoints.StartListenerAsync(Arg.Any<Endpoint>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls.Add("start " + call.Arg<Endpoint>().EndpointName);
                return Task.CompletedTask;
            });
        endpoints.StopListenerAsync(Arg.Any<Endpoint>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                calls.Add("stop " + call.Arg<Endpoint>().EndpointName);
                return Task.CompletedTask;
            });

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Endpoints.Returns(endpoints);

        var agent = new ExclusiveListenerAgent(sqs.Slots[1], runtime);

        await agent.StartAsync(CancellationToken.None);
        await agent.StopAsync(CancellationToken.None);

        calls.ShouldBe([
            "start order-sqs2", "start order-rabbit2",
            "stop order-rabbit2", "stop order-sqs2"
        ]);

        agent.Description.ShouldContain(rabbit.Slots[1].Uri.ToString());
    }

    [Fact]
    public async Task the_companion_queue_releases_the_publish_target_and_every_listen_only_slot_address()
    {
        var runtime = new MockWolverineRuntime();
        runtime.DurabilitySettings.DrainTimeout = 250.Milliseconds();
        runtime.DurabilitySettings.AssignedNodeNumber = 7;

        var pipeline = Substitute.For<IHandlerPipeline>();
        pipeline.InvokeAsync(Arg.Any<Envelope>(), Arg.Any<IChannelCallback>()).Returns(Task.CompletedTask);

        var target = new Uri("stub://release-target-1");
        var rabbit = new Uri("rabbitmq://queue/release-rabbit-1");
        var asb = new Uri("asb://queue/release-asb-1");

        var receiver = new DurableReceiver(new StubEndpoint("global-release-1", new StubTransport()), runtime, pipeline)
        {
            AlsoReleaseIncomingAt = target,
            AlsoReleaseIncomingAtListenOnlySlots = [rabbit, asb]
        };

        receiver.AnswersTo(rabbit).ShouldBeTrue();
        receiver.AnswersTo(new Uri("rabbitmq://queue/somewhere-else")).ShouldBeFalse();

        receiver.Latch();
        await receiver.DrainAsync();

        await runtime.Storage.Inbox.Received().ReleaseIncomingAsync(7, receiver.Uri);
        await runtime.Storage.Inbox.Received().ReleaseIncomingAsync(7, target);
        await runtime.Storage.Inbox.Received().ReleaseIncomingAsync(7, rabbit);
        await runtime.Storage.Inbox.Received().ReleaseIncomingAsync(7, asb);
    }
}
