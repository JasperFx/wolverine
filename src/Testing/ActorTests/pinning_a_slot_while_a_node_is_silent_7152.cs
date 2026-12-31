using System.Diagnostics;
using ActorTests.Specs.TwoNodes;
using Bobcat;
using JasperFx.Core;
using Shouldly;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace ActorTests;

// GH-7152. ApplyRestrictionsAsync() read the nodes, then ran a health check, and then placed the agents among the nodes it
// had read. A node that had gone silent still counted as a place to run agents, so pinning one slot could move a healthy one
// to it, and the call waited for that node to confirm a start
public class pinning_a_slot_while_a_node_is_silent_7152(TwoNodeSpecHost cluster) : IClassFixture<TwoNodeSpecHost>, IAsyncLifetime
{
    private readonly TaskCompletionSource _oneMayCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _oneMayCheck.TrySetResult();
        foreach (var node in cluster.Running) cluster.Node(node).GetRuntime().NodeController!.BeforeHeartbeatForTesting = null;
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task a_pin_leaves_out_a_node_that_has_gone_silent()
    {
        var token = TestContext.Current.CancellationToken;
        var one = cluster.Node("one");
        var runtime = one.GetRuntime();

        // Node one runs both slots
        await cluster.StopAsync("two");
        await cluster.WaitForSlotsAsync("one", 2);
        var slots = TwoNodeSpecHost.SlotsOwnedBy(one);

        // Node one, the leader, holds its next health check, so the silent node below is not ejected before the pin reads
        // the nodes
        runtime.NodeController!.BeforeHeartbeatForTesting = _ => _oneMayCheck.Task;

        // A node that can run the slots, and has written no health check for a while: it is gone, and nobody has noticed yet
        var self = (await runtime.Storage.Nodes.LoadNodeAsync(runtime.Options.UniqueNodeId, token))!;
        var silent = new WolverineNode
        {
            NodeId = Guid.NewGuid(),
            ControlUri = new Uri($"{self.ControlUri!.Scheme}://{Guid.NewGuid()}"),
            Description = "a node that went silent",
            Capabilities = self.Capabilities,
            Version = self.Version,
            Started = DateTimeOffset.UtcNow.AddMinutes(-5)
        };
        await runtime.Storage.Nodes.PersistAsync(silent, token);
        await runtime.Storage.Nodes.OverwriteHealthCheckTimeAsync(silent.NodeId, DateTimeOffset.UtcNow.AddMinutes(-1));

        var restrictions = new AgentRestrictions([]);
        restrictions.PinAgent(ExclusiveListenerAgent.AgentUriFor(slots[0].External), runtime.Options.Durability.AssignedNodeNumber);

        var started = Stopwatch.GetTimestamp();
        var pinning = runtime.Agents.ApplyRestrictionsAsync(restrictions, CancellationToken.None);

        // Node one's own health check goes on while the pin runs
        await Task.Delay(500.Milliseconds(), token);
        runtime.NodeController.BeforeHeartbeatForTesting = null;
        _oneMayCheck.TrySetResult();

        await pinning.WaitAsync(30.Seconds(), token);
        Stopwatch.GetElapsedTime(started).ShouldBeLessThan(20.Seconds());

        // Neither slot moved
        TwoNodeSpecHost.SlotsOwnedBy(one).Length.ShouldBe(2);
        (await SpecAssert.ContinuallyAsync(() => TwoNodeSpecHost.SlotsOwnedBy(one).Length == 2, 2.Seconds(),
            cancellation: token)).ShouldBeTrue("node one keeps both slots");
    }
}
