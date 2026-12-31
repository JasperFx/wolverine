using System.Collections.Concurrent;
using System.Diagnostics;
using CoreTests.Transports;
using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Wolverine.ComplianceTests;
using Wolverine.Configuration;
using Wolverine.Runtime;
using Wolverine.Runtime.Agents;
using Wolverine.Transports;
using Xunit;

namespace CoreTests.Runtime.Agents;

/// <summary>
///     GH-7105. A node that was frozen goes on with what it had in memory when it wakes up, next to the node its agents were
///     given to meanwhile. An agent with an <see cref="OwnershipFence" /> holds its work until this node knows it is still the
///     owner. Default timings: a health check every ten seconds, stale after a minute, so a heartbeat holds for fifty seconds
/// </summary>
public class a_node_that_was_out_of_touch_7105 : IAsyncLifetime
{
    private readonly FakeTimeProvider _clock = new(new DateTimeOffset(2026, 12, 30, 9, 0, 0, TimeSpan.Zero));
    private readonly WolverineOptions _options;
    private readonly FakeAgentFamily _family = new("fake");
    private readonly the_database_was_away_7104.ClusterStore _store = new();
    private readonly NodeAgentController _controller;
    private readonly CancellationTokenSource _stopping = new();
    private readonly Uri _agent;
    private readonly WolverineNode _peer;

    // The waits of the confirmation loop, in order. The first of a health check period or longer is the one in which the
    // others can act on what they decided before this node was back; it can be held
    private readonly ConcurrentQueue<TimeSpan> _waits = new();
    private Task _settling = Task.CompletedTask;

    public a_node_that_was_out_of_touch_7105()
    {
        _options = new WolverineOptions { ApplicationAssembly = GetType().Assembly };
        _options.Transports.NodeControlEndpoint = new FakeEndpoint("fake://self".ToUri(), EndpointRole.System);
        _options.Durability.DurabilityAgentEnabled = false;
        _options.Durability.Clock = _clock;
        _options.Durability.AssignedNodeNumber = 1;

        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(_options);
        runtime.DurabilitySettings.Returns(_options.Durability);
        runtime.Observer.Returns(Substitute.For<IWolverineObserver>());

        _controller = new NodeAgentController(runtime, _store, [_family], NullLogger<NodeAgentController>.Instance, _stopping.Token)
        {
            WaitToConfirmOwnership = async (time, token) =>
            {
                _waits.Enqueue(time);
                if (time >= _options.Durability.HealthCheckPollingTime) await _settling.WaitAsync(token);
                await Task.Delay(5, token);
            }
        };

        _agent = _family.AllAgentUris()[0];
        node(1, _options.UniqueNodeId);
        _peer = node(2, Guid.NewGuid());
    }

    public async ValueTask InitializeAsync()
    {
        await _controller.StartAgentAsync(_agent);
        await _controller.WriteHeartbeatAsync();
    }

    public async ValueTask DisposeAsync() => await _stopping.CancelAsync();

    private WolverineNode node(int number, Guid id)
    {
        var node = new WolverineNode
        {
            NodeId = id, AssignedNodeNumber = number, ControlUri = new Uri($"fake://node{number}"),
            LastHealthCheck = _clock.GetUtcNow()
        };
        node.Capabilities.AddRange(_family.AllAgentUris());
        _store.Nodes.Add(node);
        return node;
    }

    private WolverineNode self => _store.Nodes.Single(x => x.AssignedNodeNumber == 1);

    // What the leader and the new owner do while this node is silent: eject it, and start the agent
    private void givenToThePeer()
    {
        _store.Nodes.RemoveAll(x => x.AssignedNodeNumber == 1);
        _peer.ActiveAgents.Add(_agent);
        _peer.LastHealthCheck = _clock.GetUtcNow();
    }

    private void frozenFor(TimeSpan time)
    {
        _clock.Advance(time);
        _peer.LastHealthCheck = _clock.GetUtcNow();
    }

    private static async Task eventuallyAsync(Func<bool> condition, string what)
    {
        var started = Stopwatch.GetTimestamp();
        while (!condition())
        {
            if (Stopwatch.GetElapsedTime(started) > 10.Seconds()) throw new TimeoutException($"Not within 10 seconds: {what}");
            await Task.Delay(5);
        }
    }

    // Long enough for a loop that waits five milliseconds between attempts to do what it should not
    private static Task aWhileAsync() => Task.Delay(150);

    private class Work : IFencedByHeartbeat
    {
        public OwnershipFence Fence { get; set; } = null!;
        public int Told;
        public int Reloads;
        public int Confirmed;
        public bool WasInDoubtWhileReloading;
        public Func<Task>? OnReload;

        public void OwnershipInDoubt() => Interlocked.Increment(ref Told);

        public async Task ReloadAsync(CancellationToken cancellation)
        {
            WasInDoubtWhileReloading = Fence.IsInDoubt;
            Interlocked.Increment(ref Reloads);
            if (OnReload != null) await OnReload();
        }

        public void OwnershipConfirmed() => Interlocked.Increment(ref Confirmed);
    }

    private Work fenced(Uri? agent = null)
    {
        var work = new Work();
        work.Fence = _controller.FenceOwnership(agent ?? _agent, work);
        return work;
    }

    [Fact]
    public async Task a_node_that_keeps_writing_heartbeats_is_never_in_doubt()
    {
        var work = fenced();

        for (var i = 0; i < 20; i++)
        {
            _clock.Advance(10.Seconds());
            work.Fence.IsInDoubt.ShouldBeFalse();
            await _controller.WriteHeartbeatAsync();
            work.Fence.IsInDoubt.ShouldBeFalse();
        }

        work.Told.ShouldBe(0);
        _waits.ShouldBeEmpty();
    }

    [Fact]
    public void it_is_in_doubt_one_health_check_before_the_others_give_up_on_it()
    {
        var work = fenced();

        _clock.Advance(49.Seconds());
        work.Fence.IsInDoubt.ShouldBeFalse();

        _clock.Advance(1.Seconds());
        work.Fence.IsInDoubt.ShouldBeTrue();
    }

    [Fact]
    public async Task a_short_stale_timeout_is_the_limit_itself()
    {
        // Two periods, the least that forgives one missed heartbeat, would be longer than the others wait
        _options.Durability.StaleNodeTimeout = 15.Seconds();
        await _controller.WriteHeartbeatAsync();
        var work = fenced();

        _clock.Advance(14.Seconds());
        work.Fence.IsInDoubt.ShouldBeFalse();

        _clock.Advance(1.Seconds());
        work.Fence.IsInDoubt.ShouldBeTrue();
    }

    [Fact]
    public async Task a_node_that_is_leaving_is_judged_by_the_time_the_others_give_it()
    {
        // Twenty seconds, and it writes a heartbeat every two and a half
        _controller.IsLeaving = true;
        await _controller.WriteHeartbeatAsync();
        var work = fenced();

        _clock.Advance(17.Seconds());
        work.Fence.IsInDoubt.ShouldBeFalse();

        _clock.Advance(1.Seconds());
        work.Fence.IsInDoubt.ShouldBeTrue();
    }

    [Fact]
    public async Task the_heartbeat_that_ends_the_silence_does_not_end_the_doubt()
    {
        var work = fenced();
        var settled = new TaskCompletionSource();
        _settling = settled.Task;

        // The timer that writes it may well run before the first message does
        frozenFor(3.Minutes());
        await _controller.WriteHeartbeatAsync();
        work.Fence.IsInDoubt.ShouldBeTrue();

        await eventuallyAsync(() => _waits.Contains(10.Seconds()), "waiting for the others to settle");
        await aWhileAsync();
        work.Fence.IsInDoubt.ShouldBeTrue();
        work.Told.ShouldBe(1);
        work.Reloads.ShouldBe(0);

        settled.SetResult();
        await eventuallyAsync(() => work.Confirmed == 1, "confirmed");
        work.Fence.IsInDoubt.ShouldBeFalse();
    }

    [Fact]
    public async Task work_goes_on_once_the_store_says_the_agent_is_still_here()
    {
        var work = fenced();

        // Nothing but the message that asks: no timer of this node has run yet
        frozenFor(3.Minutes());
        work.Fence.IsInDoubt.ShouldBeTrue();

        await eventuallyAsync(() => work.Confirmed == 1, "confirmed");
        work.Fence.IsInDoubt.ShouldBeFalse();
        work.Told.ShouldBe(1);
        work.Reloads.ShouldBe(1);
        work.WasInDoubtWhileReloading.ShouldBeTrue();
        self.LastHealthCheck.ShouldBe(_clock.GetUtcNow());
        _controller.Agents.ContainsKey(_agent).ShouldBeTrue();
    }

    [Fact]
    public async Task an_agent_another_node_owns_now_is_stopped_at_once_and_never_let_go()
    {
        var work = fenced();
        frozenFor(3.Minutes());
        givenToThePeer();

        await _controller.WriteHeartbeatAsync();

        await eventuallyAsync(() => !_controller.Agents.ContainsKey(_agent), "stopped here");
        await aWhileAsync();
        work.Fence.IsInDoubt.ShouldBeTrue();
        work.Confirmed.ShouldBe(0);
        work.Reloads.ShouldBe(0);

        // The row is the new owner's
        _peer.ActiveAgents.ShouldContain(_agent);
        self.ActiveAgents.ShouldNotContain(_agent);
    }

    [Fact]
    public async Task an_owner_that_shows_up_while_this_node_waits_is_seen()
    {
        // The leader decided just before this node was back, and the new owner writes its row only once it has started
        var work = fenced();
        var settled = new TaskCompletionSource();
        _settling = settled.Task;

        frozenFor(3.Minutes());
        await _controller.WriteHeartbeatAsync();
        await eventuallyAsync(() => _waits.Contains(10.Seconds()), "waiting for the others to settle");
        self.ActiveAgents.Remove(_agent);
        _peer.ActiveAgents.Add(_agent);
        settled.SetResult();

        await eventuallyAsync(() => !_controller.Agents.ContainsKey(_agent), "stopped here");
        work.Confirmed.ShouldBe(0);
    }

    [Fact]
    public async Task an_agent_nobody_owns_is_claimed()
    {
        var work = fenced();
        frozenFor(3.Minutes());
        self.ActiveAgents.Clear();

        work.Fence.IsInDoubt.ShouldBeTrue();

        await eventuallyAsync(() => work.Confirmed == 1, "confirmed");
        self.ActiveAgents.ShouldContain(_agent);
    }

    [Fact]
    public async Task while_its_owner_is_silent_too_it_stays_held()
    {
        // Both were away. Whoever leads finds that out, and removes the one that is gone
        var work = fenced();
        givenToThePeer();
        _clock.Advance(3.Minutes());

        await _controller.WriteHeartbeatAsync();
        await eventuallyAsync(() => _waits.Contains(1.Seconds()), "looking again");
        await aWhileAsync();
        work.Fence.IsInDoubt.ShouldBeTrue();
        _controller.Agents.ContainsKey(_agent).ShouldBeTrue();

        _store.Nodes.Remove(_peer);
        await eventuallyAsync(() => work.Confirmed == 1, "confirmed");
        self.ActiveAgents.ShouldContain(_agent);
    }

    [Fact]
    public async Task an_outage_holds_the_work_and_ends_by_itself()
    {
        var work = fenced();
        _store.IsDown = true;
        for (var i = 0; i < 18; i++)
        {
            _clock.Advance(10.Seconds());
            await _controller.WriteHeartbeatAsync();
        }

        work.Fence.IsInDoubt.ShouldBeTrue();
        await aWhileAsync();
        work.Confirmed.ShouldBe(0);

        // Nothing here waits for the next heartbeat: the node tries every second
        _peer.LastHealthCheck = _clock.GetUtcNow();
        _store.IsDown = false;

        await eventuallyAsync(() => work.Confirmed == 1, "confirmed");
        work.Fence.IsInDoubt.ShouldBeFalse();
        self.ActiveAgents.ShouldContain(_agent);
        _peer.ActiveAgents.ShouldBeEmpty();
        _waits.ShouldAllBe(x => x == 1.Seconds() || x == 10.Seconds());
    }

    [Fact]
    public async Task an_outage_shorter_than_that_holds_nothing()
    {
        var work = fenced();
        _store.IsDown = true;
        for (var i = 0; i < 4; i++)
        {
            _clock.Advance(10.Seconds());
            await _controller.WriteHeartbeatAsync();
        }

        work.Fence.IsInDoubt.ShouldBeFalse();
        _store.IsDown = false;
        await _controller.WriteHeartbeatAsync();
        work.Fence.IsInDoubt.ShouldBeFalse();
        work.Told.ShouldBe(0);
    }

    [Fact]
    public async Task work_stays_held_while_it_cannot_be_read_again()
    {
        var failing = true;
        var work = fenced();
        work.OnReload = () => Volatile.Read(ref failing) ? throw new TimeoutException("The database is away") : Task.CompletedTask;

        frozenFor(3.Minutes());
        work.Fence.IsInDoubt.ShouldBeTrue();
        await eventuallyAsync(() => work.Reloads > 1, "tried again");
        work.Fence.IsInDoubt.ShouldBeTrue();
        work.Confirmed.ShouldBe(0);

        Volatile.Write(ref failing, false);
        await eventuallyAsync(() => work.Confirmed == 1, "confirmed");
        _waits.Count(x => x == 10.Seconds()).ShouldBe(1);
    }

    [Fact]
    public async Task what_was_read_before_a_second_silence_confirms_nothing()
    {
        var work = fenced();
        work.OnReload = () =>
        {
            // Frozen right here
            if (work.Reloads == 1)
            {
                frozenFor(3.Minutes());
                givenToThePeer();
            }

            return Task.CompletedTask;
        };

        frozenFor(3.Minutes());
        work.Fence.IsInDoubt.ShouldBeTrue();

        await eventuallyAsync(() => !_controller.Agents.ContainsKey(_agent), "stopped here");
        work.Confirmed.ShouldBe(0);
        work.Fence.IsInDoubt.ShouldBeTrue();
    }

    [Fact]
    public async Task the_only_node_of_a_cluster_waits_for_nobody()
    {
        _store.Nodes.Remove(_peer);
        var work = fenced();

        _clock.Advance(3.Minutes());
        work.Fence.IsInDoubt.ShouldBeTrue();

        await eventuallyAsync(() => work.Confirmed == 1, "confirmed");
        _waits.ShouldNotContain(x => x >= 10.Seconds());
    }

    [Fact]
    public async Task a_control_queue_that_is_polled_makes_the_wait_longer()
    {
        _options.Transports.NodeControlEndpoint = new PolledEndpoint();
        var work = fenced();

        frozenFor(3.Minutes());
        work.Fence.IsInDoubt.ShouldBeTrue();

        await eventuallyAsync(() => work.Confirmed == 1, "confirmed");
        _waits.ShouldContain(15.Seconds());
    }

    [Fact]
    public async Task an_agent_started_while_the_node_is_in_doubt_starts_held()
    {
        // The order to start it may be from before the freeze
        var first = fenced();
        var settled = new TaskCompletionSource();
        _settling = settled.Task;
        frozenFor(3.Minutes());
        await _controller.WriteHeartbeatAsync();

        var other = _family.AllAgentUris()[1];
        await _controller.StartAgentAsync(other);
        var second = fenced(other);
        second.Fence.IsInDoubt.ShouldBeTrue();

        settled.SetResult();
        await eventuallyAsync(() => first.Confirmed == 1 && second.Confirmed == 1, "both confirmed");

        await _controller.StartAgentAsync(_family.AllAgentUris()[2]);
        fenced(_family.AllAgentUris()[2]).Fence.IsInDoubt.ShouldBeFalse();
    }

    [Fact]
    public async Task an_agent_given_up_while_in_doubt_stays_held()
    {
        var work = fenced();
        frozenFor(3.Minutes());
        work.Fence.IsInDoubt.ShouldBeTrue();
        work.Fence.Dispose();

        await aWhileAsync();
        work.Fence.IsInDoubt.ShouldBeTrue();

        // The same agent, started here once more, is looked at like any other
        var next = fenced();
        await eventuallyAsync(() => !next.Fence.IsInDoubt, "confirmed");
    }

    [Fact]
    public async Task nothing_happens_in_an_application_without_such_agents()
    {
        frozenFor(3.Minutes());
        await _controller.WriteHeartbeatAsync();

        await aWhileAsync();
        _waits.ShouldBeEmpty();

        // Nor is that old gap held against the first one
        fenced().Fence.IsInDoubt.ShouldBeFalse();
    }

    [Fact]
    public void a_node_that_has_not_written_its_first_heartbeat_is_not_in_doubt()
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(_options);
        runtime.DurabilitySettings.Returns(_options.Durability);
        var fresh = new NodeAgentController(runtime, _store, [_family], NullLogger<NodeAgentController>.Instance, _stopping.Token);
        var fence = fresh.FenceOwnership(_agent, new Work());

        _clock.Advance(1.Hours());
        fence.IsInDoubt.ShouldBeFalse();
    }

    private class PolledEndpoint() : FakeEndpoint("fake://self".ToUri(), EndpointRole.System), IPolledControlEndpoint
    {
        public TimeSpan MaximumPollDelay => 5.Seconds();
    }
}
