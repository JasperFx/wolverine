using ActorTests.Backends;
using Bobcat;
using Bobcat.Xunit;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Wolverine;
using Wolverine.Bobcat;
using Wolverine.ErrorHandling;
using Wolverine.Postgresql.Transport;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace ActorTests.Specs.TwoNodes;

// GH-6945. The two-node hung-owner specifications that were Pending in Planned/hung_owner_fence_6945.cs, made real. That
// file is gone: these are all five of them. What differs from the plan:
//
//   - The node that hangs is node "two", and node "one" is the leader. A hung leader keeps its leadership lock, so no
//     slot would move at all.
//   - "The old owner's session ends" is the old owner shutting down, still never told its slot moved. A session killed
//     under a node that is still running has the node retry its lock against the new owner, a race either may win.
//   - CHANGED: without the fence, the specification does not say which of the two signals lost its version check and
//     ran again. Which node saves first is a race. It says what the version check guarantees: the light, then one
//     signal handled on each node, each exactly once, with the ConcurrencyException rule the docs tell an application
//     without the fence to add.
//   - "The process is killed" is the database ending the session that holds the slot's lock, as it does when the
//     process dies and its connections close, and the node leaving the cluster with it.
//   - Writing "at no moment was the beacon held in memory on both nodes" found a gap: a slot that started a moment
//     before its listener was registered read the missing listener as not fenced and loaded its actors, for about
//     100 milliseconds, while the old owner still held the lock. Fixed in ActorSlotOwnership.watchFenceAsync.

/// <summary>The cluster of <see cref="TwoNodeSpecHost" />, with the database queue fence turned off</summary>
public class UnfencedTwoNodeSpecHost : TwoNodeSpecHost
{
    protected override string Schema => "actor_specs_two_nodes_unfenced";

    protected override void Configure(WolverineOptions opts)
    {
        opts.Durability.FenceExclusiveDatabaseQueueListeners = false;

        // What the documentation tells an application without the fence to add: a rule for the version conflicts
        // two owners cause, so a message that loses its version check twice is not dead-lettered
        opts.Policies.OnException<ConcurrencyException>().RetryTimes(3);
    }
}

/// <summary>
///     GH-6945. The steps about a node that keeps a slot after the leader gave it to the other node: a node that stops
///     hearing from the cluster, one that freezes, and what the database queue fence does about them. Node "one" is
///     the leader, so the node that hangs is always node "two": a hung leader would keep its leadership lock, and no
///     slot would move
/// </summary>
public abstract class HungOwnerSpec(TwoNodeSpecHost app) : TwoNodeActorSpec(app), IAsyncDisposable
{
    // Run at the end of the specification, whatever became of it
    protected readonly List<Func<Task>> _cleanUp = new();
    private string? _twoCopies;
    private CancellationTokenSource? _watching;

    public async ValueTask DisposeAsync()
    {
        if (_watching != null) await _watching.CancelAsync();
        foreach (var cleanUp in _cleanUp) await cleanUp();
    }

    private IListeningAgent? slotListenerOn(string node, Guid id) =>
        App.Node(node).GetRuntime().Endpoints.FindListeningAgent(slotOf(App.Node(node), id).External.Uri);

    private string fenceOn(string node, Guid id) => slotListenerOn(node, id)?.FenceStatus.ToString() ?? "(no listener)";

    private string safeFenceOn(string node, Guid id)
    {
        try
        {
            return fenceOn(node, id);
        }
        catch (Exception e)
        {
            return e.GetType().Name;
        }
    }

    // ---- arrange ---------------------------------------------------------------------------

    [Given("node {node} is the leader")]
    public Task GivenTheLeader(string node) =>
        SpecAssert.EventuallyAsync($"node {node} is the leader", () => App.Node(node).GetRuntime().IsLeader(), true,
            timeout: Timeout);

    [Given("the beacon {id} is held in memory on node {node}")]
    public Task GivenInMemoryOn(Guid id, string node) => ThenInMemoryOn(id, node);

    [Given("from now on, a watch notes any moment the beacon {id} is held in memory on both nodes")]
    public void GivenWatchingForTwoCopies(Guid id)
    {
        _watching = new CancellationTokenSource();
        var token = _watching.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                var holding = App.Running.ToArray().Where(node =>
                {
                    try
                    {
                        return isInMemoryOn(App.Node(node), id);
                    }
                    catch (Exception)
                    {
                        // The node stopped while it was being looked at
                        return false;
                    }
                }).ToArray();

                if (holding.Length > 1 && _twoCopies == null)
                {
                    _twoCopies = $"on nodes {string.Join(" and ", holding)} at {DateTime.UtcNow:HH:mm:ss.fff}, fences " +
                                 string.Join(", ", holding.Select(node => $"{node}={safeFenceOn(node, id)}"));
                }

                await Task.Delay(10, CancellationToken.None);
            }
        }, CancellationToken.None);
    }

    // The node's heartbeat stops, so the leader decides it is gone, but its listeners and its database sessions
    // carry on: a node cut off from the rest of the cluster, and not from the database
    [Given("node {node} stops hearing from the cluster, and is never told that its slot moved")]
    public void GivenNeverHearsItsSlotMoved(string node) => App.Node(node).GetRuntime().Agents.DisableHealthChecks();

    // The poll of the slot's listener stops in the middle, holding the database lock, and the node's heartbeat stops:
    // a long GC pause, a paused VM or a process stopped with SIGSTOP, which keeps its connections open
    [Given("node {node} freezes while it owns the slot of the beacon {id}, and keeps its database session")]
    public async Task GivenFrozen(string node, Guid id)
    {
        var listener = (PostgresqlQueueListener)((ListeningAgent)slotListenerOn(node, id)!).Listener!;
        var frozen = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        listener.BeforePollForTesting = async _ =>
        {
            listener.BeforePollForTesting = null;
            frozen.TrySetResult();

            // Deliberately not the poll's token: a frozen process does not notice being told to stop
            await resume.Task;
        };

        _cleanUp.Add(() =>
        {
            resume.TrySetResult();
            return Task.CompletedTask;
        });

        await frozen.Task.WaitAsync(Timeout);
        App.Node(node).GetRuntime().Agents.DisableHealthChecks();
    }

    [Given("the leader gives the slot of the beacon {id} to node {node}")]
    public Task GivenTheSlotGivenTo(Guid id, string node) =>
        SpecAssert.EventuallyAsync($"node {node} owns the slot", () => slotOf(App.Node(node), id).IsOwned, true,
            timeout: Timeout);

    // GH-7020. A node that has just taken a database queue slot sends through the slot's queue until it has read what
    // waited there; after that it takes the local shortcut to its own copy of the slot
    // A node owns the slot a moment before its listener accepts, and has nothing to catch up on until then
    [Given("node {node} has caught up on the slot of the beacon {id}")]
    public async Task GivenCaughtUp(string node, Guid id)
    {
        await SpecAssert.EventuallyAsync($"node {node} listens to the slot",
            () => slotListenerOn(node, id) is { Status: ListeningStatus.Accepting }, true, timeout: Timeout);

        // GH-7122. A broker slot catches up by a round trip, which takes a message
        await SlotWarmUps.CatchUpAsync(App.Node(node), Timeout);
        await SpecAssert.EventuallyAsync($"node {node} caught up",
            () => slotListenerOn(node, id) is { Status: ListeningStatus.Accepting } &&
                  (slotOf(App.Node(node), id).External.GlobalPartitionCatchUp?.IsCaughtUp ?? true), true, timeout: Timeout);
    }

    [Given("node {node} is waiting for the slot of the beacon {id}")]
    public Task GivenWaitingFor(string node, Guid id) => ThenWaitingFor(node, id);

    // ---- act -------------------------------------------------------------------------------

    [When("{message} is sent from node {node}, and nothing waits for it to be handled")]
    public Task WhenSentWithoutWaiting(object message, string node) => App.Node(node).MessageBus().SendAsync(message).AsTask();

    [When("a Signal for the beacon {id} is sent from each node at the same moment")]
    public async Task WhenSignalledFromBothNodes(Guid id)
    {
        await Task.WhenAll(App.Running.ToArray()
            .Select(node => App.Node(node).MessageBus().SendAsync(new Signal(id)).AsTask()));

        // The light, then one signal per node
        await SpecAssert.EventuallyAsync("messages handled", async () => (await storedBeaconAsync(id))?.HandledOn.Count ?? 0,
            3, timeout: Timeout);
    }

    [When("node {node} shuts down, which ends its session with the database")]
    public Task WhenShutsDown(string node) => App.StopAsync(node);

    // The database ends the sessions that hold the node's slot locks, as it does when the process dies and its
    // connections close. The node is out of the cluster from then on
    [When("node {node}'s process is killed while it holds the lock of the beacon {id}'s slot")]
    public async Task WhenKilled(string node, Guid id)
    {
        var key = PostgresqlQueueFence.LockKeyFor((PostgresqlQueue)slotOf(App.Node(node), id).External);

        var unpooled = new NpgsqlConnectionStringBuilder(Servers.PostgresConnectionString) { Pooling = false };
        await using var conn = new NpgsqlConnection(unpooled.ConnectionString);
        await conn.OpenAsync();
        await using var kill = conn.CreateCommand();
        kill.CommandText = "select pg_terminate_backend(pid, 5000) from pg_locks where locktype = 'advisory' " +
                           "and objsubid = 1 and ((classid::bigint << 32) | objid::bigint) = @key " +
                           "and database = (select oid from pg_database where datname = current_database())";
        kill.Parameters.AddWithValue("key", key);
        await kill.ExecuteNonQueryAsync();

        App.Kill(node, async () =>
        {
            foreach (var cleanUp in _cleanUp) await cleanUp();
        });
    }

    // ---- assert ----------------------------------------------------------------------------

    [Then("node {node} is waiting for the slot of the beacon {id}, and reads nothing from it")]
    public Task ThenWaitingFor(string node, Guid id) =>
        SpecAssert.EventuallyAsync($"the fence on node {node}", () => fenceOn(node, id),
            nameof(ListenerFenceStatus.Waiting), timeout: Timeout);

    [Then("node {node} starts reading the slot of the beacon {id}")]
    public Task ThenStartsReading(string node, Guid id) =>
        SpecAssert.EventuallyAsync($"the fence on node {node}", () => fenceOn(node, id), nameof(ListenerFenceStatus.Held),
            timeout: Timeout);

    [Then("after {time}, the messages of the beacon {id} are still only the ones handled on nodes {nodes}")]
    public async Task ThenStillOnlyHandledOn(string time, Guid id, string nodes)
    {
        // Nothing is meant to happen in the meantime, so this waits a fixed time and no longer
        await Task.Delay(Elapsed.Parse(time));
        SpecAssert.Check("handled on", string.Join(", ", (await storedBeaconAsync(id))?.HandledOn ?? []), nodes);
    }

    [Then("the beacon {id} first handled its light on node {node}, then one Signal on each node")]
    public async Task ThenSignalledOnEachNode(Guid id, string node)
    {
        var handledOn = (await storedBeaconAsync(id))?.HandledOn ?? [];
        SpecAssert.Check("handled first on", handledOn.FirstOrDefault() ?? "(nothing)", node);

        // Which signal saved first is a race; the version check makes the other run again against what the first saved
        SpecAssert.Check("signals handled on", string.Join(", ", handledOn.Skip(1).Order()), "one, two");
    }

    [Then("at no moment was the beacon {id} held in memory on both nodes")]
    public void ThenNeverInMemoryOnBoth(Guid id) =>
        SpecAssert.Check("held in memory on both nodes", _twoCopies ?? "never", "never");

    [Then("the health of node {node}'s listener for the beacon {id}'s slot is {status}, and names node {holder} as holding its lock")]
    public async Task ThenHealthNamesTheHolder(string node, Guid id, HealthStatus status, string holder)
    {
        var holderNumber = App.Node(holder).GetRuntime().Options.Durability.AssignedNodeNumber;
        var agent = slotListenerOn(node, id)!;

        await SpecAssert.EventuallyAsync("health", () => agent.FenceHealth("slot")?.Status.ToString() ?? "(healthy)",
            status.ToString(), timeout: Timeout);

        // A PostgreSQL session holding a slot's lock calls itself "wolverine node {number} {service}"
        var named = $"wolverine node {holderNumber} ";
        await SpecAssert.EventuallyAsync("names the holder",
            () => agent.FenceHealth("slot")?.Data["holder"].ToString()?.Contains(named) ?? false, true, timeout: Timeout);
    }
}

// GH-6945. Each specification below has a cluster of its own: a node hangs in every one of them
[BobcatFeature("A hung owner of an actor slot")]
[BobcatRule("With the fence on, an actor is never in memory on two nodes, even when the old owner never hears its slot moved")]
public class a_hung_owner_with_the_fence_on : HungOwnerSpec, IClassFixture<TwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_hung_owner_with_the_fence_on(TwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task the_new_owner_waits_while_the_old_owner_still_holds_the_slot()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenInMemoryOn(theBeacon, "two");
        GivenWatchingForTwoCopies(theBeacon);
        GivenNeverHearsItsSlotMoved("two");
        await GivenTheSlotGivenTo(theBeacon, "one");

        await WhenSentFrom(new Signal(theBeacon), "one");

        await ThenWaitingFor("one", theBeacon);
        await ThenNotInMemoryOn(theBeacon, "one");
        await ThenHandledOn(theBeacon, "two, two");
        ThenNeverInMemoryOnBoth(theBeacon);
    }
}

[BobcatFeature("A hung owner of an actor slot")]
[BobcatRule("With the fence on, an actor is never in memory on two nodes, even when the old owner never hears its slot moved")]
public class a_hung_owner_that_shuts_down : HungOwnerSpec, IClassFixture<TwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_hung_owner_that_shuts_down(TwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task the_new_owner_takes_over_when_the_old_owners_session_ends()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        GivenWatchingForTwoCopies(theBeacon);
        GivenNeverHearsItsSlotMoved("two");
        await GivenTheSlotGivenTo(theBeacon, "one");
        await GivenWaitingFor("one", theBeacon);

        await WhenShutsDown("two");

        await ThenStartsReading("one", theBeacon);

        await WhenSentFrom(new Signal(theBeacon), "one");

        await ThenHandledOn(theBeacon, "two, one");
        ThenNeverInMemoryOnBoth(theBeacon);
    }
}

// What an application that turns the fence off risks. GH-7056: the fence is on by default for an actor slot on
// database queues in Balanced mode, and turning it off logs a warning at startup
[BobcatFeature("A hung owner of an actor slot")]
[BobcatRule("With the fence off, the version check still keeps an actor's state right, but both nodes' handlers run")]
public class a_hung_owner_with_the_fence_off : HungOwnerSpec, IClassFixture<UnfencedTwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_hung_owner_with_the_fence_off(UnfencedTwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task two_owners_without_the_fence_keep_the_state_right_at_the_cost_of_running_twice()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        GivenNeverHearsItsSlotMoved("two");
        await GivenTheSlotGivenTo(theBeacon, "one");
        await GivenCaughtUp("one", theBeacon);

        await WhenSignalledFromBothNodes(theBeacon);

        await ThenSignalledOnEachNode(theBeacon, "two");
    }
}

[BobcatFeature("A hung owner of an actor slot")]
[BobcatRule("A frozen owner keeps its lock, so its slot stands still but is never read twice")]
public class a_frozen_owner : HungOwnerSpec, IClassFixture<TwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_frozen_owner(TwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task the_new_owner_waits_for_a_frozen_owner_and_says_who_holds_the_lock()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenFrozen("two", theBeacon);
        await GivenTheSlotGivenTo(theBeacon, "one");

        await WhenSentWithoutWaiting(new Signal(theBeacon), "one");

        await ThenWaitingFor("one", theBeacon);
        await ThenStillOnlyHandledOn("2 seconds", theBeacon, "two");
        await ThenHealthNamesTheHolder("one", theBeacon, HealthStatus.Degraded, "two");
    }
}

[BobcatFeature("A hung owner of an actor slot")]
[BobcatRule("A frozen owner keeps its lock, so its slot stands still but is never read twice")]
public class a_frozen_owner_that_is_killed : HungOwnerSpec, IClassFixture<TwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_frozen_owner_that_is_killed(TwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("two");
    }

    [BobcatSpec]
    public async Task the_new_owner_takes_the_slot_when_the_frozen_owner_dies()
    {
        await GivenTheLeader("one");
        GivenOwnedBy("two", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "two");
        await GivenFrozen("two", theBeacon);
        await GivenTheSlotGivenTo(theBeacon, "one");
        await GivenWaitingFor("one", theBeacon);
        await WhenSentWithoutWaiting(new Signal(theBeacon), "one");

        await WhenKilled("two", theBeacon);

        await ThenStartsReading("one", theBeacon);
        await ThenHandledOn(theBeacon, "two, one");
    }
}
