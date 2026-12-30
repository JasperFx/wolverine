using System.Globalization;
using Bobcat;
using Bobcat.Runtime;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace ActorTests.Specs;

// GH-6942 / GH-6943. The steps about mailbox limits, the control lane and the failure budget, written about pumps
public abstract partial class ActorSpec
{
    [Given("the pump {id} is installed")]
    public Task GivenPump(Guid id) => GivenReceived(new InstallPump(id));

    [Given("the pump {id} is in the middle of a slow reading of {value}")]
    public async Task GivenPumpBusy(Guid id, double value)
    {
        shutTheValveUntilCleanUp(id);
        await App.Host.MessageBus().SendAsync(new PumpReadingSlowly(id, value));
        await SpecAssert.EventuallyAsync("slow readings running", () => Valve.WaitingAt(id), 1, timeout: Timeout);
    }

    [Given("the readings {readings} are waiting in the pump {id}'s mailbox")]
    public async Task GivenPumpReadingsWaiting(string readings, Guid id)
    {
        var values = readings.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        var expected = queueOf(typeof(Pump), id) + values.Length;
        foreach (var value in values)
        {
            await App.Host.MessageBus().SendAsync(new PumpReading(id, double.Parse(value, CultureInfo.InvariantCulture)));
        }

        await SpecAssert.EventuallyAsync("waiting in the mailbox", () => queueOf(typeof(Pump), id), expected, timeout: Timeout);
    }

    [Given("{count} more readings are waiting in the pump {id}'s mailbox")]
    public async Task GivenMorePumpReadingsWaiting(int count, Guid id)
    {
        var expected = queueOf(typeof(Pump), id) + count;
        for (var i = 0; i < count; i++) await App.Host.MessageBus().SendAsync(new PumpReading(id, i));
        await SpecAssert.EventuallyAsync("waiting in the mailbox", () => queueOf(typeof(Pump), id), expected, timeout: Timeout);
    }

    [Given("something outside the pump {id}'s mailbox, an InvokeAsync(), has saved the reading {value}")]
    public Task GivenPumpReadingOutsideTheMailbox(Guid id, double value) =>
        App.Host.MessageBus().InvokeAsync(new PumpReading(id, value));

    [Given("an operator has stopped the pump {id}")]
    public Task GivenPumpStopAsked(Guid id) => WhenPumpStopAsked(id);

    // The readings behind the stop find no pump and fail, which is not what the specification is about
    [When("the pump {id} is let through, and nobody waits for its backlog")]
    public Task WhenPumpLetThroughWithoutWaiting(Guid id)
    {
        Valve.Open(id);
        return Task.CompletedTask;
    }

    [Then("the pump {id} took {count} reading(s) before it stopped")]
    public void ThenPumpTook(Guid id, int count) =>
        SpecAssert.Check("readings taken", Pump.Taken.GetValueOrDefault(id), count);

    private readonly List<ListeningStatus> _pumpListenerStatuses = [];

    private ListeningStatus listenerStatusOfPump(Guid id) =>
        theRuntime.Endpoints.FindListeningAgent(mailboxSlotOf(typeof(Pump), id).External.Uri)?.Status ?? ListeningStatus.Unknown;

    // A wave is over once every reading of it that does not fit was turned away, so the slot is never sent more at once
    // than its listener's limit
    [Given("{count} readings have been sent to the pump {id}, {wave} at a time")]
    public async Task GivenPumpFloodedInWaves(int count, int wave, Guid id)
    {
        var fits = 0;
        for (var sent = 0; sent < count; sent += wave)
        {
            for (var i = 0; i < wave; i++) await App.Host.MessageBus().SendAsync(new PumpReading(id, i));
            if (sent == 0)
            {
                await SpecAssert.EventuallyAsync("mailbox full", () => queueOf(typeof(Pump), id) >= 10, true, timeout: Timeout);
                fits = queueOf(typeof(Pump), id);
            }

            await SpecAssert.EventuallyAsync("turned away", async () => (await deadLettersOf<PumpReading>()).TotalCount,
                sent + wave - fits, timeout: Timeout);
            _pumpListenerStatuses.Add(listenerStatusOfPump(id));
        }

        // The listener's limit is checked on a timer
        for (var i = 0; i < 10; i++)
        {
            await Task.Delay(200.Milliseconds());
            _pumpListenerStatuses.Add(listenerStatusOfPump(id));
        }
    }

    [Then("the listener of the pump {id}'s slot was accepting messages all along")]
    public void ThenPumpsListenerNeverPaused(Guid id) =>
        SpecAssert.Check("listener", string.Join(", ", _pumpListenerStatuses.Append(listenerStatusOfPump(id)).Distinct()),
            ListeningStatus.Accepting.ToString());

    [When("the reading {value} arrives for the pump {id}")]
    public async Task WhenPumpReadingArrives(double value, Guid id)
    {
        // Not a tracked session: a reading the pump holds is never finished while this step runs. The step is over once
        // the reading waits in the mailbox, or has been given a moment to be turned away
        var before = queueOf(typeof(Pump), id);
        await App.Host.MessageBus().SendAsync(new PumpReading(id, value));
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        while (queueOf(typeof(Pump), id) <= before &&
               System.Diagnostics.Stopwatch.GetElapsedTime(started) < 1.Seconds())
        {
            await Task.Delay(20);
        }

        // A reading that parks the pump parks it in memory at once, and the park is recorded in the registry in the
        // background. An operator finds a parked pump there, so the step is over when it can be found
        var identity = UriOf(typeof(Pump), id);
        if (slotHolding(typeof(Pump), id).TryFind(identity.ToString(), out var activation) && activation.IsPaused)
        {
            await SpecAssert.EventuallyAsync("status", () => statusOfAsync(identity), ActorStatus.Paused.ToString(), timeout: Timeout);
        }
    }

    [Given("{count} readings of the pump {id} have failed for good")]
    public async Task GivenPumpFailures(int count, Guid id)
    {
        for (var i = 0; i < count; i++) await failReadingAsync(id);
    }

    [Given("{count} readings of the pump {id} have failed for good, {gap} apart")]
    public async Task GivenPumpFailuresApart(int count, Guid id, string gap)
    {
        for (var i = 0; i < count; i++)
        {
            if (i > 0) await GivenElapsed(gap);
            await failReadingAsync(id);
        }
    }

    [When("another reading of the pump {id} fails for good")]
    public Task WhenPumpReadingFails(Guid id) => failReadingAsync(id);

    // A reading below zero fails every attempt and is dead-lettered, which is what these steps are about
    private Task failReadingAsync(Guid id) =>
        App.Host.TrackActivity().Timeout(Timeout).DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.SendAsync(new PumpReading(id, -1)).AsTask()));

    [When("the pump {id} is let through")]
    public async Task WhenPumpLetThrough(Guid id)
    {
        await App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
        {
            Valve.Open(id);
            return Task.CompletedTask;
        }));
    }

    [When("the pump {id}'s depth is looked up in the registry")]
    public async Task WhenPumpLookedUp(Guid id) => _pumpSnapshot = await theRegistry.FindAsync(UriOf(typeof(Pump), id));

    private ActorSnapshot? _pumpSnapshot;
    private IReadOnlyList<ActorMailboxDepth>? _deepest;

    [When("the {count} deepest mailboxes are asked for")]
    public async Task WhenDeepestAskedFor(int count) => _deepest = await theRegistry.DeepestMailboxesAsync(count);

    [When("an operator stops the pump {id}, and it is not resumed")]
    public async Task WhenPumpStoppedWithoutResume(Guid id)
    {
        var result = await theRegistry.StopAsync(UriOf(typeof(Pump), id));
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    [When("an operator cancels the pump {id}'s {name} reminder, and it is not resumed")]
    public async Task WhenPumpReminderCancelledWithoutResume(Guid id, string name)
    {
        var result = await theRegistry.CancelReminderAsync(UriOf(typeof(Pump), id), name);
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    [When("an operator asks for the pump {id} to be dropped from memory")]
    public async Task WhenPumpPassivationAsked(Guid id)
    {
        var result = await theRegistry.PassivateAsync(UriOf(typeof(Pump), id));
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    // GH-6942 (12/29). The controls at a full mailbox. None of these waits for the control to be handled: the pump is in
    // the middle of a reading, and the control waits its turn behind the readings already there
    [Given("an operator has asked for the pump {id} to be dropped from memory")]
    public Task GivenPumpPassivationAsked(Guid id) => WhenPumpPassivationAsked(id);

    [When("an operator stops the pump {id}")]
    public async Task WhenPumpStopAsked(Guid id)
    {
        var result = await theRegistry.StopAsync(UriOf(typeof(Pump), id));
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    [When("an operator cancels the {name} reminder of the pump {id}")]
    public async Task WhenPumpReminderCancelAsked(string name, Guid id)
    {
        var result = await theRegistry.CancelReminderAsync(UriOf(typeof(Pump), id), name);
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    [Then("the pump {id} no longer has a {name} reminder")]
    public Task ThenPumpReminderGone(Guid id, string name) =>
        SpecAssert.EventuallyAsync($"{name} reminder",
            async () => (await theRegistry.RemindersAsync(UriOf(typeof(Pump), id))).Any(x => x.Name == name), false,
            timeout: Timeout);

    [Then("the {actorType} {id} is no longer held in memory")]
    public Task ThenNoLongerInMemory(Type actorType, Guid id) =>
        SpecAssert.EventuallyAsync("held in memory", () => isInMemory(actorType, id), false, timeout: Timeout);

    [Then("none of Wolverine's own controls is in the dead letter queue")]
    public async Task ThenNoControlDeadLettered()
    {
        var count = (await deadLettersOf<StopActor>()).TotalCount + (await deadLettersOf<PassivateActor>()).TotalCount +
                    (await deadLettersOf<ControlActorReminder>()).TotalCount;
        SpecAssert.Check("dead-lettered controls", count, 0);
    }

    [When("a caller asks the pump {id} to take the reading {value}")]
    public async Task WhenPumpAsked(Guid id, double value) =>
        await captureAsync(async () => await App.Host.MessageBus().AskActorAsync<PumpReadings>(new AskPumpReading(id, value), 5.Seconds()));

    // ---- assert ----------------------------------------------------------------------------

    [Then("the pump {id} has the saved readings {readings}")]
    public Task ThenPumpReadings(Guid id, string readings) =>
        SpecAssert.EventuallyAsync("readings",
            async () => string.Join(", ", ((await theRegistry.StateAsync<Pump>(id))?.Readings ?? [])
                .Select(x => x.ToString(CultureInfo.InvariantCulture))), readings, timeout: Timeout);

    [Then("{count} message(s) wait in the pump {id}'s mailbox")]
    public Task ThenPumpQueue(int count, Guid id) =>
        SpecAssert.EventuallyAsync("waiting", () => queueOf(typeof(Pump), id), count, timeout: Timeout);

    [Then("the reading {value} is in the dead letter queue because the pump's mailbox was full")]
    public Task ThenDeadLetteredForAFullMailbox(double value) =>
        SpecAssert.EventuallyAsync("dead-lettered for a full mailbox",
            async () => (await deadLettersOf<PumpReading>()).Envelopes
                .Count(x => x.ExceptionType == typeof(ActorMailboxFullException).FullName), 1, timeout: Timeout);

    [Then("nothing is in the dead letter queue for the pump's readings")]
    public async Task ThenNoPumpReadingDeadLettered()
    {
        var results = await deadLettersOf<PumpReading>();
        SpecAssert.Check("dead-lettered", results.TotalCount, 0);
    }

    private Task<DeadLetterEnvelopeResults> deadLettersOf<T>() =>
        theRuntime.Storage.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery { MessageType = typeof(T).ToMessageTypeName() },
            CancellationToken.None);

    [Then("the pump {id} is parked, because {reason}")]
    public async Task ThenPumpParked(Guid id, string reason)
    {
        await SpecAssert.EventuallyAsync("parked", async () => (await theRegistry.FindAsync(UriOf(typeof(Pump), id)))?.IsParked ?? false,
            true, timeout: Timeout);
        var snapshot = await theRegistry.FindAsync(UriOf(typeof(Pump), id));
        SpecAssert.Check("status", snapshot?.Record.Status, ActorStatus.Paused);
        SpecAssert.Fact(snapshot?.Record.PausedReason?.Contains(reason) == true,
            $"the reason, '{snapshot?.Record.PausedReason}', says '{reason}'");
    }

    [Then("the pump {id} is not parked")]
    public async Task ThenPumpNotParked(Guid id)
    {
        var snapshot = await theRegistry.FindAsync(UriOf(typeof(Pump), id));
        SpecAssert.Check("parked", snapshot?.IsParked ?? false, false);
        SpecAssert.Check("status", snapshot?.Record.Status, ActorStatus.Active);
    }

    [Then("the registry says {count} message(s) wait in the pump's mailbox")]
    public void ThenSnapshotDepth(int count) => SpecAssert.Check("depth", _pumpSnapshot?.MailboxDepth, count);

    [Then("the deepest mailboxes are {expected}")]
    public void ThenDeepest(string expected) =>
        SpecAssert.Check("deepest", string.Join(", ", (_deepest ?? []).Select(x => $"{labelOf(x.Actor)} with {x.Depth}")), expected);

    private readonly Dictionary<string, string> _labels = new();

    /// <summary>A name to show for an actor identity in the deepest-mailbox answer</summary>
    protected void Label(Type actorType, Guid id, string label) => _labels[UriOf(actorType, id).ToString()] = label;

    private string labelOf(string actor) => _labels.TryGetValue(actor, out var label) ? label : actor;

    [Then("the pump {id} has completed")]
    public Task ThenPumpCompleted(Guid id) =>
        SpecAssert.EventuallyAsync("status", () => statusOfAsync(UriOf(typeof(Pump), id)),
            NotInTheRegistry, timeout: Timeout);

    [Then("the pump {id} has run {count} self test(s)")]
    public Task ThenPumpSelfTests(Guid id, int count) =>
        SpecAssert.EventuallyAsync("self tests", async () => (await theRegistry.StateAsync<Pump>(id))?.SelfTests ?? -1, count,
            timeout: Timeout);
}
