using System.Diagnostics;
using ActorTests.Specs.TwoNodes;
using Wolverine.Runtime;
using JasperFx.Core;
using Shouldly;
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
    private readonly TaskCompletionSource _twoMayCheck = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public ValueTask DisposeAsync()
    {
        _oneMayCheck.TrySetResult();
        _twoMayCheck.TrySetResult();
        foreach (var node in cluster.Running) cluster.Node(node).GetRuntime().NodeController!.BeforeHeartbeatForTesting = null;
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task a_pin_leaves_out_a_node_that_has_gone_silent()
    {
        var one = cluster.Node("one");
        var two = cluster.Node("two");
        var slotOfOne = TwoNodeSpecHost.SlotsOwnedBy(one).Single();
        var slotOfTwo = TwoNodeSpecHost.SlotsOwnedBy(two).Single();

        // Node two goes silent for good. Node one, the leader, holds its own next health check, so nobody has ejected node
        // two yet when the pin reads the nodes
        two.GetRuntime().NodeController!.BeforeHeartbeatForTesting = _ => _twoMayCheck.Task;
        one.GetRuntime().NodeController!.BeforeHeartbeatForTesting = _ => _oneMayCheck.Task;
        await Task.Delay(4.Seconds(), TestContext.Current.CancellationToken);

        var restrictions = new AgentRestrictions([]);
        restrictions.PinAgent(ExclusiveListenerAgent.AgentUriFor(slotOfOne.External),
            one.GetRuntime().Options.Durability.AssignedNodeNumber);

        var started = Stopwatch.GetTimestamp();
        var pinning = one.GetRuntime().Agents.ApplyRestrictionsAsync(restrictions, CancellationToken.None);

        // Node one's own health check goes on while the pin runs, and finds node two gone
        await Task.Delay(500.Milliseconds(), TestContext.Current.CancellationToken);
        one.GetRuntime().NodeController!.BeforeHeartbeatForTesting = null;
        _oneMayCheck.TrySetResult();

        await pinning.WaitAsync(30.Seconds(), TestContext.Current.CancellationToken);
        Stopwatch.GetElapsedTime(started).ShouldBeLessThan(20.Seconds());

        // The pinned slot never moved, and node one takes over node two's slot
        slotOfOne.IsOwned.ShouldBeTrue();
        await Poll.UntilAsync(() => TwoNodeSpecHost.SlotsOwnedBy(one).Length == 2, 30.Seconds());
        TwoNodeSpecHost.SlotsOwnedBy(one).Select(x => x.Index).ShouldContain(slotOfTwo.Index);
    }
}
