using System.Diagnostics;
using System.Globalization;
using Bobcat;
using JasperFx.Core;
using Wolverine;

namespace ActorTests.Specs;

// The steps about invoking a message for an actor (InvokeAsync: the caller runs the message and waits for it, where
// a sent message goes to the actor's mailbox), and about members that are not saved with an actor's state
public abstract partial class ActorSpec
{
    private readonly List<Exception?> _invokes = [];
    private TimeSpan _invokeTook;

    private async Task invokeAsync(object message, TimeSpan? timeout = null)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            await App.Host.MessageBus().InvokeAsync(message, CancellationToken.None, timeout);
            _invokes.Add(null);
        }
        catch (Exception e)
        {
            // How an invoke ends is what these specifications are about, so a later step judges it
            _invokes.Add(e);
        }

        _invokeTook = watch.Elapsed;
    }

    private void shutTheValveUntilCleanUp(Guid id)
    {
        Valve.Shut(id);
        _longRunningCleanUp.Add(() =>
        {
            Valve.Open(id);
            return Task.CompletedTask;
        });
    }

    // ---- arrange ---------------------------------------------------------------------------

    [Given("{message} has been invoked")]
    public async Task GivenInvoked(object message)
    {
        await App.Host.MessageBus().InvokeAsync(message);
    }

    [Given("the gauges {one} and {other} live in the same slot")]
    public void GivenGaugesInTheSameSlot(Guid one, Guid other) =>
        SpecAssert.Check("slot", mailboxSlotOf(typeof(Gauge), other).Index, mailboxSlotOf(typeof(Gauge), one).Index);

    [Given("the gauge {id} is in the middle of a RecordPressureSlowly of {value} from its mailbox")]
    public async Task GivenInTheMiddleOfASlowRecording(Guid id, double value)
    {
        shutTheValveUntilCleanUp(id);
        await App.Host.MessageBus().SendAsync(new RecordPressureSlowly(id, value));
        await SpecAssert.EventuallyAsync("slow recordings running", () => Valve.WaitingAt(id), 1, timeout: Timeout);
    }

    // ---- act -------------------------------------------------------------------------------

    [When("{message} is invoked")]
    public Task WhenInvoked(object message) => invokeAsync(message);

    [When("{message} is invoked with a timeout of {timeout}")]
    public Task WhenInvokedWithTimeout(object message, string timeout) => invokeAsync(message, Elapsed.Parse(timeout));

    [When("RecordPressureSlowly messages of {one} and {other} are invoked for the gauge {id} at the same time, and both have loaded the gauge before either records its pressure")]
    public async Task WhenTwoInvokesOverlap(double one, double other, Guid id)
    {
        shutTheValveUntilCleanUp(id);

        var first = invokeAsync(new RecordPressureSlowly(id, one));
        var second = invokeAsync(new RecordPressureSlowly(id, other));

        // Each handler runs on a gauge that is already loaded, so two waiting at the valve have both loaded it
        await SpecAssert.EventuallyAsync("slow recordings running", () => Valve.WaitingAt(id), 2, timeout: Timeout);
        Valve.Open(id);

        await Task.WhenAll(first, second);
    }

    // ---- assert ----------------------------------------------------------------------------

    [Then("the invoke succeeds")]
    public void ThenInvokeSucceeded()
    {
        SpecAssert.Check("invokes", _invokes.Count, 1);
        SpecAssert.Fact(_invokes.All(x => x == null), $"the invoke threw nothing. It threw: {_invokes.FirstOrDefault(x => x != null)}");
    }

    [Then("the invoke took at least {time}")]
    public void ThenInvokeTookAtLeast(string time) =>
        SpecAssert.Fact(_invokeTook >= Elapsed.Parse(time), $"the invoke took at least {time}. It took {_invokeTook}");

    [Then("both invokes succeed")]
    public void ThenBothInvokesSucceeded()
    {
        SpecAssert.Check("invokes", _invokes.Count, 2);
        SpecAssert.Fact(_invokes.All(x => x == null), $"neither invoke threw. One threw: {_invokes.FirstOrDefault(x => x != null)}");
    }

    [Then("the RecordPressureSlowly handler of the gauge {id} ran {times} times")]
    public void ThenSlowRecordingRan(Guid id, int times) => SpecAssert.Check("runs", Valve.PassagesAt(id), times);

    private async Task<string> pressuresOfAsync(Guid id)
    {
        var gauge = await storedActorStateAsync<Gauge>(id);
        return string.Join(", ", (gauge?.Pressures ?? []).Select(x => x.ToString("0.0", CultureInfo.InvariantCulture)));
    }

    [Then("the gauge {id} has stored the pressures {pressures}")]
    public async Task ThenPressures(Guid id, string pressures) =>
        SpecAssert.Check("pressures", await pressuresOfAsync(id), pressures);

    [Then("the gauge {id} has stored the pressures {pressures}, in either order")]
    public async Task ThenPressuresInEitherOrder(Guid id, string pressures)
    {
        var gauge = await storedActorStateAsync<Gauge>(id);
        var stored = (gauge?.Pressures ?? []).Order().Select(x => x.ToString("0.0", CultureInfo.InvariantCulture));
        SpecAssert.Check("pressures", string.Join(", ", stored), pressures);
    }

    [Then("the gauge {id} is still in the middle of its RecordPressureSlowly")]
    public void ThenStillInTheMiddle(Guid id) =>
        SpecAssert.Check("slow recordings running", Valve.WaitingAt(id), 1);

    [Then("the gauge {id} has relayed {count} pressure(s)")]
    public async Task ThenRelays(Guid id, int count)
    {
        var gauge = await storedActorStateAsync<Gauge>(id);
        SpecAssert.Check("relays", gauge?.Relays ?? -1, count);
    }

    [Then("the gauge {id} wrote down {lastSeen} as the pressure it last saw")]
    public async Task ThenNotedLastSeen(Guid id, string lastSeen)
    {
        var gauge = await storedActorStateAsync<Gauge>(id);
        SpecAssert.Check("noted", gauge?.NotedLastSeen ?? "(no gauge)", lastSeen);
    }

    [Then("the gauge {id} has stored {pings} ping(s), {pongs} pong(s) and {echoes} echo(es)")]
    public async Task ThenPingsPongsAndEchoes(Guid id, int pings, int pongs, int echoes)
    {
        var gauge = await storedActorStateAsync<Gauge>(id);
        SpecAssert.Fact(gauge != null, "the gauge is stored");
        if (gauge == null) return;

        SpecAssert.Check("pings", gauge.Pings, pings);
        SpecAssert.Check("pongs", gauge.Pongs, pongs);
        SpecAssert.Check("echoes", gauge.Echoes, echoes);
    }
}
