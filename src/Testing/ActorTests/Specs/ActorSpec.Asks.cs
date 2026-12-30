using System.Diagnostics;
using System.Globalization;
using Bobcat;
using Bobcat.Runtime;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Runtime.RemoteInvocation;
using Wolverine.Tracking;

namespace ActorTests.Specs;

// GH-6939. The steps about asking an actor through its mailbox with AskActorAsync()
public abstract partial class ActorSpec
{
    private object? _answer;
    private Exception? _askFailure;
    private TimeSpan _askTook;

    [Given("the thermostat {id} is installed with the readings {readings}")]
    public async Task GivenThermostat(Guid id, string readings)
    {
        await GivenReceived(new InstallThermostat(id));
        foreach (var value in parseReadings(readings)) await GivenReceived(new RecordTemperature(id, value));
    }

    [Given("something outside the thermostat {id}'s mailbox, an InvokeAsync(), has recorded {value}")]
    public Task GivenRecordedOutsideTheMailbox(Guid id, double value) =>
        App.Host.MessageBus().InvokeAsync(new RecordTemperature(id, value));

    [Given("the thermostat {id} is in the middle of recording {value} slowly")]
    public async Task GivenThermostatBusy(Guid id, double value)
    {
        shutTheValveUntilCleanUp(id);
        await App.Host.MessageBus().SendAsync(new RecordTemperatureSlowly(id, value));
        await SpecAssert.EventuallyAsync("slow recordings running", () => Valve.WaitingAt(id), 1, timeout: Timeout);
    }

    [Given("the reading {value} is waiting in the thermostat {id}'s mailbox")]
    public async Task GivenReadingWaiting(double value, Guid id)
    {
        var before = queueOf(typeof(Thermostat), id);
        await App.Host.MessageBus().SendAsync(new RecordTemperature(id, value));
        await SpecAssert.EventuallyAsync("waiting in the mailbox", () => queueOf(typeof(Thermostat), id), before + 1,
            timeout: Timeout);
    }

    protected int queueOf(Type actorType, Guid id) =>
        mailboxSlotOf(actorType, id).TryFind(UriOf(actorType, id).ToString(), out var activation) ? activation.QueueCount : 0;

    [When("a caller outside any actor asks {question}")]
    public Task WhenAsked(object question) => askAsync(question, null);

    [When("a caller outside any actor asks {question}, waiting at most {timeout}")]
    public Task WhenAskedWithTimeout(object question, string timeout) => askAsync(question, Elapsed.Parse(timeout));

    [When("a caller outside any actor asks {question}, and the thermostat {id} is let through once the ask waits behind its other messages")]
    public async Task WhenAskedBehindTheMailbox(object question, Guid id)
    {
        var before = queueOf(typeof(Thermostat), id);
        await captureAsync(async () =>
        {
            var pending = App.Host.MessageBus().AskActorAsync<ThermostatReadings>(question, 30.Seconds());
            await SpecAssert.EventuallyAsync("waiting in the mailbox", () => queueOf(typeof(Thermostat), id), before + 1,
                timeout: Timeout);
            Valve.Open(id);
            return await pending;
        });
    }

    private Task askAsync(object question, TimeSpan? timeout)
    {
        var bus = App.Host.MessageBus();
        return captureAsync(async () => question is PassAlong pass
            ? await bus.AskActorAsync<PassedAlong>(pass, timeout)
            : await bus.AskActorAsync<ThermostatReadings>(question, timeout));
    }

    private async Task captureAsync(Func<Task<object>> ask)
    {
        _answer = null;
        _askFailure = null;
        var started = Stopwatch.GetTimestamp();
        try
        {
            _answer = await ask();
        }
        catch (Exception e)
        {
            _askFailure = e;
        }

        _askTook = Stopwatch.GetElapsedTime(started);
    }

    [When("the thermostat {id} is let through")]
    public async Task WhenThermostatLetThrough(Guid id)
    {
        await App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(_ =>
        {
            Valve.Open(id);
            return Task.CompletedTask;
        }));
    }

    [When("the caller's {time} have passed")]
    public Task WhenCallersTimePassed(string time) => Task.Delay(Elapsed.Parse(time));

    [When("{message} is sent to start the line")]
    public Task WhenTheLineStarts(object message) => WhenReceived(message);

    // ---- assert ----------------------------------------------------------------------------

    [Then("the caller is answered with the readings {readings}")]
    public void ThenAnsweredWithReadings(string readings)
    {
        SpecAssert.Check("outcome", _askFailure?.GetType().Name ?? "answered", "answered");
        if (_answer is ThermostatReadings answer)
        {
            SpecAssert.Check("readings", formatReadings(answer.Readings), readings);
        }
    }

    [Then("the caller is told the ask failed, with the handler's failure {failure}")]
    public void ThenTheAskFailed(string failure)
    {
        SpecAssert.Check("outcome", _askFailure?.GetType().Name ?? "answered", nameof(ActorAskFailedException));
        SpecAssert.Fact(_askFailure is WolverineRequestReplyException,
            "the failure is a WolverineRequestReplyException, as a failed remote invoke is");
        SpecAssert.Fact(_askFailure?.Message.Contains(failure) == true, $"the failure says '{failure}'");
    }

    [Then("the caller is told the ask was refused because the actor is {reason}")]
    public void ThenTheAskWasRefused(ActorAskRefusal reason)
    {
        SpecAssert.Check("outcome", _askFailure?.GetType().Name ?? "answered", nameof(ActorAskRefusedException));
        if (_askFailure is ActorAskRefusedException refused) SpecAssert.Check("reason", refused.Reason, reason);
    }

    [Then("the caller is told the ask timed out after {timeout}")]
    public void ThenTheAskTimedOut(string timeout)
    {
        SpecAssert.Check("outcome", _askFailure?.GetType().Name ?? "answered", nameof(ActorAskTimeoutException));
        SpecAssert.Fact(_askFailure is TimeoutException, "the failure is a TimeoutException, as a timed-out remote invoke is");
        if (_askFailure is ActorAskTimeoutException timedOut) SpecAssert.Check("timeout", timedOut.Timeout, Elapsed.Parse(timeout));
    }

    [Then("the caller was told within {time}")]
    public void ThenToldWithin(string time)
    {
        var limit = Elapsed.Parse(time);
        SpecAssert.Check("told", _askTook <= limit ? $"within {time}" : $"after {_askTook.TotalSeconds:F1} seconds", $"within {time}");
    }

    [Then("the thermostat {id} has the saved readings {readings}")]
    public Task ThenThermostatReadings(Guid id, string readings) =>
        SpecAssert.EventuallyAsync("readings",
            async () => formatReadings((await theRegistry.StateAsync<Thermostat>(id))?.Readings ?? []), readings,
            timeout: Timeout);

    [Then("the thermostat {id}'s TakeTemperature handler ran {count} time(s)")]
    public void ThenTakeTemperatureRan(Guid id, int count) =>
        SpecAssert.Check("runs", Thermostat.TakeTemperatureRuns.GetValueOrDefault(id), count);

    [Then("the thermostat {id}'s long answer was told to stop")]
    public Task ThenToldToStop(Guid id) =>
        SpecAssert.EventuallyAsync("told to stop", () => Thermostat.ToldToStop.GetValueOrDefault(id), true, timeout: Timeout);

    [Then("no TakeTemperature is in the dead letter queue")]
    public async Task ThenNoTakeTemperatureDeadLettered()
    {
        // Long enough for a retried and dead-lettered message to have got there
        await Task.Delay(1.Seconds());
        var query = new Wolverine.Persistence.Durability.DeadLetterManagement.DeadLetterEnvelopeQuery
        {
            MessageType = Wolverine.Util.WolverineMessageNaming.ToMessageTypeName(typeof(TakeTemperature))
        };
        var results = await theRuntime.Storage.DeadLetters.QueryAsync(query, CancellationToken.None);
        SpecAssert.Check("dead-lettered", results.TotalCount, 0);
    }

    [Then("the relay {id} wrote down {outcomes}")]
    public Task ThenRelayOutcomes(Guid id, string outcomes) =>
        SpecAssert.EventuallyAsync("outcomes",
            async () => string.Join(", ", (await theRegistry.StateAsync<Relay>(id))?.Outcomes ?? []), outcomes,
            timeout: 30.Seconds());

    private static double[] parseReadings(string readings) => readings.Split(',', StringSplitOptions.TrimEntries |
            StringSplitOptions.RemoveEmptyEntries).Select(x => double.Parse(x, CultureInfo.InvariantCulture)).ToArray();

    private static string formatReadings(IEnumerable<double> readings) =>
        string.Join(", ", readings.Select(x => x.ToString(CultureInfo.InvariantCulture)));

    /// <summary>Relays that all live in one slot</summary>
    protected Guid[] relaysInOneSlot(int count)
    {
        var first = Guid.NewGuid();
        var slot = mailboxSlotOf(typeof(Relay), first).Index;
        var relays = new List<Guid> { first };
        while (relays.Count < count)
        {
            var next = Guid.NewGuid();
            if (mailboxSlotOf(typeof(Relay), next).Index == slot) relays.Add(next);
        }

        return relays.ToArray();
    }
}
