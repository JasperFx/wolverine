using System.Diagnostics;
using System.Text.Json;
using ActorTests.Backends;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using JasperFx.Core;
using JasperFx.Core.Reflection;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;
using Wolverine.Postgresql.Transport;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace ActorTests.Specs.TwoNodes;

/// <summary>
///     A cluster of two nodes of one application, "one" and "two", in one process: actors in PostgreSQL with their two
///     slots on PostgreSQL queues, and the leader spreading the slots over the nodes. The cluster's timings are short,
///     so it settles and reacts in seconds
/// </summary>
public class TwoNodeSpecHost : IAsyncLifetime
{
    /// <summary>The database schema of this cluster. A host that needs different settings takes its own</summary>
    protected virtual string Schema => "actor_specs_two_nodes";

    /// <summary>Settings of a cluster that differs from this one, applied to both nodes</summary>
    protected virtual void Configure(WolverineOptions opts)
    {
    }

    /// <summary>Where the slots are: on PostgreSQL queues, unless a host puts them on another transport</summary>
    protected virtual PostgresqlActors Backend { get; } = new();

    private readonly Dictionary<string, IHost> _nodes = new();

    // GH-6945. Nodes a specification killed: out of the cluster, torn down with the fixture
    private readonly List<(IHost Host, Func<Task> BeforeTearDown)> _killed = new();

    public IHost One => _nodes["one"];

    /// <summary>The names of the nodes that are running</summary>
    public IReadOnlyCollection<string> Running => _nodes.Keys;

    public IHost Node(string name) =>
        _nodes.TryGetValue(name, out var host) ? host : throw new InvalidOperationException($"Node {name} is not running");

    internal static ActorSlot[] SlotsOwnedBy(IHost node) =>
        node.GetRuntime().ActorRuntime()!.AllSlots().Where(x => x.IsOwned).ToArray();

    public async ValueTask InitializeAsync()
    {
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");

        await startAsync("one");
        await startAsync("two");

        // The leader gives each node one of the two slots
        await WaitForSlotsAsync("one", 1);
        await WaitForSlotsAsync("two", 1);
    }

    private async Task startAsync(string name)
    {
        _nodes[name] = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ActorSpecsTwoNodes";
                opts.Durability.Mode = DurabilityMode.Balanced;
                opts.Durability.HealthCheckPollingTime = 1.Seconds();
                opts.Durability.NodeReassignmentPollingTime = 1.Seconds();
                opts.Durability.CheckAssignmentPeriod = 1.Seconds();
                opts.Durability.StaleNodeTimeout = 3.Seconds();

                opts.Discovery.DisableConventionalDiscovery().IncludeType<Beacon>().IncludeType(typeof(KeepersTelephone));
                opts.Services.AddSingleton(new SpecNode(name));

                // The specifications move the application's clock themselves
                opts.Services.ShareClock();

                Backend.PersistMessages(opts, Schema, autoPurgeQueues: false);
                opts.AddSagaType<Beacon>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t =>
                    {
                        Backend.UseSlots(opts, t, Schema, "beacons", 2);
                        SlotWarmUps.Include(opts, t);
                    });

                    // Only a specification's own step delivers a reminder
                    actors.ReminderPollingTime = 1.Hours();
                });

                opts.Services.AddResourceSetupOnStartup();

                Configure(opts);
            }).StartAsync();
    }

    public async Task WaitForSlotsAsync(string node, int count)
    {
        var host = Node(node);
        var started = Stopwatch.GetTimestamp();
        while (SlotsOwnedBy(host).Length != count)
        {
            if (Stopwatch.GetElapsedTime(started) > 90.Seconds())
            {
                throw new TimeoutException($"Node {node} owned {SlotsOwnedBy(host).Length} slot(s) after 90 seconds, not {count}");
            }

            await Task.Delay(50);
        }

        // A slot's registered actors and reminders are loaded in the background
        foreach (var slot in SlotsOwnedBy(host)) await slot.Loaded.WaitAsync(30.Seconds());

        // GH-7122. A broker slot that just started on the node catches up by a round trip, which takes a message
        await SlotWarmUps.CatchUpAsync(host, 30.Seconds());
    }

    /// <summary>The node stops cleanly, as it does when its process is shut down</summary>
    public async Task StopAsync(string name)
    {
        var host = Node(name);
        _nodes.Remove(name);

        await host.StopAsync();
        host.Dispose();
    }

    /// <summary>
    ///     GH-6945. The node is out of the cluster at once, without stopping: what the rest of the cluster sees when its
    ///     process is killed. The caller ends its database sessions; the host itself is torn down with the fixture
    /// </summary>
    public void Kill(string name, Func<Task> beforeTearDown)
    {
        var host = Node(name);
        _nodes.Remove(name);
        _killed.Add((host, beforeTearDown));
    }

    public async ValueTask DisposeAsync()
    {
        BobcatClock.Reset();
        foreach (var name in _nodes.Keys.Reverse().ToArray()) await StopAsync(name);

        foreach (var (host, beforeTearDown) in _killed)
        {
            try
            {
                await beforeTearDown();
                await host.StopAsync().WaitAsync(30.Seconds());
            }
            catch (Exception)
            {
                // A killed node is torn down the hard way
            }

            host.Dispose();
        }
    }
}

/// <summary>
///     The steps of the specifications about a cluster of two nodes. Every step says which node it is about; the steps
///     of <see cref="ActorVocabulary" /> read the registry, which is the same from either node
/// </summary>
public abstract class TwoNodeActorSpec(TwoNodeSpecHost app) : ActorVocabulary(app.One)
{
    private static readonly JsonSerializerOptions StoredActorStateJson = new() { PropertyNameCaseInsensitive = true };

    protected readonly TwoNodeSpecHost App = app;

    private ActorControlResult? _answer;

    // A control given on one node takes effect on the node that owns the actor
    protected override Task checkStatusAsync(Uri actor, string expected) =>
        SpecAssert.EventuallyAsync("status", () => statusOfAsync(actor), expected, timeout: Timeout);

    private protected static ActorSlot slotOf(IHost node, Guid id)
    {
        var actors = node.GetRuntime().ActorRuntime()!;
        return actors.SlotFor(actors.TypeFor(typeof(Beacon))!, ActorIdentity.UriFor("beacon", id).ToString(), null);
    }

    /// <summary>The id of a beacon whose slot this node owns</summary>
    public Guid IdOfABeaconOwnedBy(string node)
    {
        var host = App.Node(node);
        while (true)
        {
            var candidate = Guid.NewGuid();
            if (slotOf(host, candidate).IsOwned) return candidate;
        }
    }

    protected static bool isInMemoryOn(IHost node, Guid id)
    {
        var identity = ActorIdentity.UriFor("beacon", id).ToString();
        return slotOf(node, id).TryFind(identity, out var activation) && activation.IsLoaded;
    }

    protected async Task<Beacon?> storedBeaconAsync(Guid id)
    {
        var state = await theRuntime.SagaStorage.ReadSagaAsync(typeof(Beacon).FullNameInCode(), id, CancellationToken.None);
        return state?.State.Deserialize<Beacon>(StoredActorStateJson);
    }

    // A message for a slot another node owns travels through the slot's queue, which that node polls
    private static readonly TimeSpan CrossesTheCluster = 30.Seconds();

    /// <summary>What the last message sent from a node caused, on every running node</summary>
    protected ITrackedSession? LastSession { get; private set; }

    // Waits for everything the message caused on any running node, and fails the step when handling it failed
    private async Task sendFromAsync(string node, object message)
    {
        var session = App.Node(node).TrackActivity().Timeout(CrossesTheCluster);
        foreach (var other in App.Running.Where(x => x != node)) session = session.AlsoTrack(App.Node(other));

        LastSession = await session.SendMessageAndWaitAsync(message);
    }

    private IActorRegistry registryOn(string node) => App.Node(node).Services.GetRequiredService<IActorRegistry>();

    // ---- arrange ---------------------------------------------------------------------------

    [Given("node {node} owns the slot of the beacon {id}")]
    public void GivenOwnedBy(string node, Guid id)
    {
        SpecAssert.Check($"node {node} owns the slot", slotOf(App.Node(node), id).IsOwned, true);

        // One node at a time
        foreach (var other in App.Running.Where(x => x != node))
        {
            SpecAssert.Check($"node {other} owns the slot", slotOf(App.Node(other), id).IsOwned, false);
        }
    }

    [Given("{message} has been sent from node {node}")]
    public Task GivenSentFrom(object message, string node) => sendFromAsync(node, message);

    [Given("node {node} has stopped, and node {survivor} has started its slot")]
    public Task GivenNodeStopped(string node, string survivor) => WhenNodeStops(node, survivor);

    // GH-7088
    [Given("the keeper of the beacon {id} has answered on node {node} that they see {what}")]
    public async Task GivenTheKeeperAnsweredOn(string node, Guid id, string what)
    {
        await WhenTheKeeperAnswersOn(node, id, what);
        SpecAssert.Check("outcome", _reply?.Outcome, ActorReplyOutcome.Accepted);
    }

    private ActorReplyResult? _reply;

    // ---- act -------------------------------------------------------------------------------

    [When("{message} is sent from node {node}")]
    public Task WhenSentFrom(object message, string node) => sendFromAsync(node, message);

    private TimeSpan _signalsTook;

    // GH-7113. Real time: how long a message waits in the queue of a slot another node owns
    [When("node {node} sends the beacon {id} {count} signals, each one once the one before it has been handled")]
    public async Task WhenSignalledInTurnFrom(string node, Guid id, int count)
    {
        var started = Stopwatch.GetTimestamp();
        for (var i = 0; i < count; i++) await sendFromAsync(node, new Signal(id));
        _signalsTook = Stopwatch.GetElapsedTime(started);
    }

    [Then("all of the signals were handled within {time}")]
    public void ThenTheSignalsTookLessThan(string time) =>
        SpecAssert.Check($"handled within {time}", _signalsTook < Elapsed.Parse(time) ? $"within {time}" : $"after {_signalsTook}",
            $"within {time}");

    // GH-7113
    [Then("node {node} reads the queue of the beacon {id} every {time}")]
    public void ThenTheSlotIsReadEvery(string node, Guid id, string time)
    {
        var host = App.Node(node);
        var agent = host.GetRuntime().Endpoints.FindListeningAgent(slotOf(host, id).External.Uri) as ListeningAgent;
        SpecAssert.Check("read every", (agent?.Listener as PostgresqlQueueListener)?.PollingInterval.ToString() ?? "(no listener)",
            Elapsed.Parse(time).ToString());
    }

    [When("{message} is invoked on node {node}")]
    public Task WhenInvokedOn(object message, string node) => App.Node(node).MessageBus().InvokeAsync(message);

    [When("an operator on node {node} pauses the beacon {id} because {reason}")]
    public async Task WhenPausedFrom(string node, Guid id, string reason) =>
        _answer = await registryOn(node).PauseAsync(ActorIdentity.UriFor("beacon", id), reason);

    [When("an operator on node {node} drops the beacon {id} from memory")]
    public async Task WhenPassivatedFrom(string node, Guid id) =>
        _answer = await registryOn(node).PassivateAsync(ActorIdentity.UriFor("beacon", id));

    [When("node {node} stops, and node {survivor} has started its slot")]
    public async Task WhenNodeStops(string node, string survivor)
    {
        await App.StopAsync(node);
        await App.WaitForSlotsAsync(survivor, 2);
    }

    private string? _askAnswer;

    [When("a caller on node {node} asks {question}")]
    public async Task WhenAskedFrom(string node, object question) =>
        _askAnswer = (await App.Node(node).MessageBus().AskActorAsync<BeaconAnswer>(question, CrossesTheCluster)).Text;

    private Exception? _askFailure;

    [When("a caller on node {node} asks {question} with no timeout of its own")]
    public async Task WhenAskedWithNoTimeoutFrom(string node, object question)
    {
        try
        {
            await App.Node(node).MessageBus().AskActorAsync<BeaconAnswer>(question);
        }
        catch (Exception e)
        {
            _askFailure = e;
        }
    }

    [Then("the caller is told the ask timed out after {timeout}")]
    public void ThenTheAskTimedOut(string timeout)
    {
        SpecAssert.Check("outcome", _askFailure?.GetType().Name ?? "answered", nameof(ActorAskTimeoutException));
        if (_askFailure is ActorAskTimeoutException timedOut) SpecAssert.Check("timeout", timedOut.Timeout, Elapsed.Parse(timeout));
    }

    [Then("the caller is answered with {answer}")]
    public void ThenTheAnswerIs(string answer) => SpecAssert.Check("answer", _askAnswer ?? "(no answer)", answer);

    [When("the keeper of the beacon {id} answers on node {node}, with the request's token, that they see {what}")]
    public async Task WhenTheKeeperAnswersOn(string node, Guid id, string what) =>
        _reply = await registryOn(node).ReplyToRequestAsync(KeepersTelephone.Tokens[id], new KeeperAnswered(what),
            CrossesTheCluster);

    [When("{time} later, the slots of node {node} look for due reminders")]
    public async Task WhenTimePassesOn(string time, string node)
    {
        BobcatClock.Controllable().Advance(Elapsed.Parse(time));

        var actors = App.Node(node).GetRuntime().ActorRuntime()!;
        actors.FireDueReminders();

        // A delivered reminder is on its way until its message has succeeded, and its state is saved
        await SpecAssert.EventuallyAsync("reminders being handled", () => actors.HasRemindersInFlight(), false, timeout: Timeout);
    }

    // ---- assert ----------------------------------------------------------------------------

    [Then("node {node} owns {count} of the application's 2 slots")]
    public void ThenSlotsOwnedBy(string node, int count) =>
        SpecAssert.Check("slots owned", TwoNodeSpecHost.SlotsOwnedBy(App.Node(node)).Length, count);

    [Then("the registry answers {outcome}")]
    public void ThenAnswered(ActorControlOutcome outcome) =>
        SpecAssert.Check("outcome", _answer?.Outcome.ToString() ?? "(no control was given)", outcome.ToString());

    [Then("the keeper is told {outcome}")]
    public void ThenTheKeeperIsTold(string outcome) =>
        SpecAssert.Check("outcome", _reply?.Outcome.ToString() ?? "(no reply was given)", outcome);

    [Then("the beacon {id} has written down that its keeper saw {what}")]
    public async Task ThenTheKeeperSaw(Guid id, string what) =>
        SpecAssert.Check("saw", (await storedBeaconAsync(id))?.KeeperSaw ?? "(no beacon)", what);

    [Then("the messages of the beacon {id} were handled on nodes {nodes}, in that order")]
    public Task ThenHandledOn(Guid id, string nodes) =>
        SpecAssert.EventuallyAsync("handled on",
            async () => string.Join(", ", (await storedBeaconAsync(id))?.HandledOn ?? []), nodes, timeout: Timeout);

    [Then("the beacon {id} is held in memory on node {node}")]
    public Task ThenInMemoryOn(Guid id, string node) =>
        SpecAssert.EventuallyAsync($"held in memory on {node}", () => isInMemoryOn(App.Node(node), id), true, timeout: Timeout);

    [Then("the beacon {id} is not held in memory on node {node}")]
    public Task ThenNotInMemoryOn(Guid id, string node) =>
        SpecAssert.EventuallyAsync($"held in memory on {node}", () => isInMemoryOn(App.Node(node), id), false, timeout: Timeout);

    [Then("the beacon {id} was dimmed on node {node}")]
    public Task ThenDimmedOn(Guid id, string node) =>
        SpecAssert.EventuallyAsync("dimmed on", async () => (await storedBeaconAsync(id))?.DimmedOn ?? "(no beacon)", node,
            timeout: Timeout);
}
