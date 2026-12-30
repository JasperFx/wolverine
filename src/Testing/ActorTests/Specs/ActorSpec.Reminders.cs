using System.Diagnostics;
using System.Globalization;
using Bobcat;
using Bobcat.Engine;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Specs;

/// <summary>
///     A length of time, written the way a specification reads it: <c>Elapsed.Minutes(15)</c> renders "15 minutes"
/// </summary>
public sealed class Elapsed
{
    private readonly string _text;

    private Elapsed(TimeSpan value, int amount, string unit)
    {
        Value = value;
        _text = amount == 1 ? $"1 {unit}" : $"{amount} {unit}s";
    }

    public TimeSpan Value { get; }

    public static Elapsed Seconds(int seconds) => new(TimeSpan.FromSeconds(seconds), seconds, "second");

    public static Elapsed Minutes(int minutes) => new(TimeSpan.FromMinutes(minutes), minutes, "minute");

    public static Elapsed Hours(int hours) => new(TimeSpan.FromHours(hours), hours, "hour");

    public override string ToString() => _text;

    /// <summary>Reads a length of time as a specification writes it: "15 minutes", "1 hour", "30 seconds", "1 day"</summary>
    public static TimeSpan Parse(string text)
    {
        var parts = text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length != 2 || !int.TryParse(parts[0], out var amount))
        {
            throw new FormatException($"'{text}' is not a length of time such as '15 minutes'");
        }

        return parts[1].TrimEnd('s') switch
        {
            "millisecond" => TimeSpan.FromMilliseconds(amount),
            "second" => TimeSpan.FromSeconds(amount),
            "minute" => TimeSpan.FromMinutes(amount),
            "hour" => TimeSpan.FromHours(amount),
            "day" => TimeSpan.FromDays(amount),
            _ => throw new FormatException($"'{text}' is not a length of time such as '15 minutes'")
        };
    }

    /// <summary>A time of day on the fixed date every specification's clock starts from: "09:00"</summary>
    public static DateTimeOffset At(string timeOfDay)
    {
        var time = TimeOnly.ParseExact(timeOfDay, "HH:mm");
        return new DateTimeOffset(2027, 3, 1, time.Hour, time.Minute, 0, TimeSpan.Zero);
    }
}

// The steps about reminders, about an operator's controls over them, and about pausing and resuming an actor.
//
// The specification host's slots look for due reminders once an hour of real time, so a reminder is only ever
// delivered by a step of a specification: by time passing, or by the slots being told to look
public abstract partial class ActorSpec
{
    // What the registry answered to the last "an operator asks..." step
    private ActorControlResult? _registryAnswer;

    private protected ActorSlot reminderSlotOf(Type actorType, Guid id)
    {
        var identity = UriOf(actorType, id).ToString();
        var actors = theRuntime.ActorRuntime()!;
        if (!actors.TryResolve(identity, out var type, out _, out var tenant))
        {
            throw new InvalidOperationException($"{identity} does not name an actor of this application");
        }

        return actors.SlotFor(type, identity, tenant);
    }

    // Every actor of ActorSpecHost is kept in the lightweight saga table
    private async Task<T?> storedReminderActorAsync<T>(Guid id) where T : Saga
    {
        var storage = await SagaSupport<Guid, T>.EnrollAndFetchSagaStorage(new MessageContext(theRuntime));
        await using (storage.ConfigureAwait(false))
        {
            return await storage.LoadAsync(id, CancellationToken.None);
        }
    }

    // ---- time ------------------------------------------------------------------------------

    [Given("{time} has passed")]
    public Task GivenElapsed(string time) => letTimePassAsync(BobcatClock.Controllable(), Elapsed.Parse(time));

    [When("{time} passes")]
    public Task WhenElapsed(string time) => letTimePassAsync(BobcatClock.Controllable(), Elapsed.Parse(time));

    // As WhenTimePasses does for an actor's reminders: the clock moves to each reminder as it comes due, the reminder
    // is delivered to its actor's mailbox, and its message is handled before the clock moves on. Wolverine's own step
    // needs an act before it, so it cannot follow an arrangement
    private async Task letTimePassAsync(ControllableTimeProvider clock, TimeSpan duration)
    {
        var actors = theRuntime.ActorRuntime()!;
        var end = clock.GetUtcNow() + duration;

        for (var fired = 0; fired < 10_000; fired++)
        {
            if (actors.NextReminderDue() is not { } due || due > end) break;

            if (due > clock.GetUtcNow()) clock.SetUtcNow(due);

            // A slot that skips a missed occurrence delivers nothing, but moves the reminder on, so time keeps passing.
            // Only a reminder still due where the clock stands, one that cannot be delivered now, ends the window, as
            // a tracked session's own reminder play does
            if (actors.FireDueReminders() == 0 && actors.NextReminderDue() is { } still && still <= clock.GetUtcNow()) break;

            await dueRemindersAreHandledAsync();
        }

        clock.SetUtcNow(end);
    }

    [When("the slots next look for due reminders")]
    public async Task WhenSlotsLookForDueReminders()
    {
        theRuntime.ActorRuntime()!.FireDueReminders();
        await dueRemindersAreHandledAsync();
    }

    [Then("no reminder is ready to be delivered")]
    public void ThenNoReminderToDeliver() =>
        SpecAssert.Check("delivered", theRuntime.ActorRuntime()!.FireDueReminders(), 0);

    // A delivered reminder is on its way until its message has succeeded, and its state is saved, or has failed
    private protected async Task dueRemindersAreHandledAsync()
    {
        var actors = theRuntime.ActorRuntime()!;
        var started = Stopwatch.GetTimestamp();
        using var poll = new PeriodicTimer(TimeSpan.FromMilliseconds(10));

        while (actors.HasRemindersInFlight())
        {
            if (Stopwatch.GetElapsedTime(started) > Timeout)
            {
                SpecAssert.Fail($"A reminder's message was still being handled after {Timeout.TotalSeconds} seconds");
                return;
            }

            await poll.WaitForNextTickAsync();
        }
    }

    // ---- the slot of an actor stopping and starting, as it does when the slot moves ------------

    [Given("the slot of the {actorType} {id} has stopped on this node")]
    public async Task GivenSlotStopped(Type actorType, Guid id)
    {
        var slot = reminderSlotOf(actorType, id);
        await theRuntime.Endpoints.StopListenerAsync(slot.External, CancellationToken.None);
    }

    [Given("the slot of the {actorType} {id} has started again")]
    public async Task GivenSlotStartedAgain(Type actorType, Guid id)
    {
        var slot = reminderSlotOf(actorType, id);
        await theRuntime.Endpoints.StartListenerAsync(slot.External, CancellationToken.None);

        // Its actors, their pauses and their reminders are read back from storage
        await slot.Loaded.WaitAsync(Timeout);
    }

    // ---- an operator's controls --------------------------------------------------------------

    // A reminder control goes through the actor's own mailbox, so the step is over once the actor has applied it
    private async Task<ActorControlResult> throughTheMailboxAsync(Func<IActorRegistry, Task<ActorControlResult>> control)
    {
        ActorControlResult? result = null;
        await App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            result = await control(theRegistry);
        }));

        return result!;
    }

    [Given("an operator has cancelled the {name} reminder of the {actorType} {id}")]
    public async Task GivenReminderCancelled(Type actorType, Guid id, string name)
    {
        var result = await throughTheMailboxAsync(x => x.CancelReminderAsync(UriOf(actorType, id), name));
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    [When("an operator cancels the {name} reminder of the {actorType} {id}")]
    public async Task WhenReminderCancelled(Type actorType, Guid id, string name)
    {
        _registryAnswer = await throughTheMailboxAsync(x => x.CancelReminderAsync(UriOf(actorType, id), name));
    }

    [Given("an operator has moved the {name} reminder of the {actorType} {id} to {time} from now")]
    public async Task GivenReminderRescheduled(Type actorType, Guid id, string name, string time)
    {
        var nextDue = Clock.GetUtcNow().Add(Elapsed.Parse(time));
        var result = await throughTheMailboxAsync(x => x.RescheduleReminderAsync(UriOf(actorType, id), name, nextDue));
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    [When("an operator moves the {name} reminder of the {actorType} {id} to {time} from now")]
    public async Task WhenReminderRescheduled(Type actorType, Guid id, string name, string time)
    {
        var nextDue = Clock.GetUtcNow().Add(Elapsed.Parse(time));
        _registryAnswer =
            await throughTheMailboxAsync(x => x.RescheduleReminderAsync(UriOf(actorType, id), name, nextDue));
    }

    [Given("an operator has asked for the {name} reminder of the {actorType} {id} to fire now")]
    public async Task GivenReminderFiredNow(Type actorType, Guid id, string name)
    {
        var result = await throughTheMailboxAsync(x => x.FireReminderNowAsync(UriOf(actorType, id), name));
        SpecAssert.Check("outcome", result.Outcome, ActorControlOutcome.Accepted);
    }

    [When("an operator asks for the {name} reminder of the {actorType} {id} to fire now")]
    public async Task WhenReminderFiredNow(Type actorType, Guid id, string name)
    {
        _registryAnswer = await throughTheMailboxAsync(x => x.FireReminderNowAsync(UriOf(actorType, id), name));
    }

    [When("an operator asks to pause the {actorType} {id} because {reason}")]
    public async Task WhenPauseAsked(Type actorType, Guid id, string reason)
    {
        _registryAnswer = await theRegistry.PauseAsync(UriOf(actorType, id), reason);
    }

    [When("an operator asks to resume the {actorType} {id}")]
    public async Task WhenResumeAsked(Type actorType, Guid id)
    {
        _registryAnswer = await theRegistry.ResumeAsync(UriOf(actorType, id));
    }

    [Then("the registry answers {outcome}")]
    public void ThenRegistryAnswers(ActorControlOutcome outcome)
    {
        SpecAssert.Fact(_registryAnswer != null, "an operator asked the registry for something");
        if (_registryAnswer != null) SpecAssert.Check("outcome", _registryAnswer.Outcome, outcome);
    }

    // ---- reminders -----------------------------------------------------------------------------

    [Then("the {actorType} {id} has a {name} reminder that is next due in {time}")]
    public async Task ThenReminderNextDueIn(Type actorType, Guid id, string name, string time)
    {
        var reminder = (await theRegistry.RemindersAsync(UriOf(actorType, id))).FirstOrDefault(x => x.Name == name);
        SpecAssert.Fact(reminder != null, $"the actor has a reminder named '{name}'");
        if (reminder != null) SpecAssert.Check("next due", reminder.NextDue, Clock.GetUtcNow().Add(Elapsed.Parse(time)));
    }

    // ---- a paused actor's mailbox ---------------------------------------------------------------

    private int heldBy(Type actorType, Guid id)
    {
        var identity = UriOf(actorType, id).ToString();
        return reminderSlotOf(actorType, id).TryFind(identity, out var activation) ? activation.QueueCount : 0;
    }

    private async Task sendReadingsAsync(Guid id, string readings)
    {
        foreach (var value in readings.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            await App.Host.MessageBus().SendAsync(new DeviceReading(id, double.Parse(value, CultureInfo.InvariantCulture)));
        }
    }

    [Given("the readings {readings} have been sent to the device {id} one after another, and wait in its mailbox")]
    public async Task GivenReadingsWaiting(Guid id, string readings)
    {
        await sendReadingsAsync(id, readings);
        await SpecAssert.EventuallyAsync("messages waiting in the mailbox", () => heldBy(typeof(Device), id),
            readings.Split(',').Length, timeout: Timeout);
    }

    [When("the readings {readings} are sent to the device {id} one after another")]
    public Task WhenReadingsSent(Guid id, string readings) => sendReadingsAsync(id, readings);

    [Then("the {actorType} {id} is holding {count} message(s) in its mailbox")]
    public async Task ThenHolding(Type actorType, Guid id, int count)
    {
        await SpecAssert.EventuallyAsync("count", () => heldBy(actorType, id), count, timeout: Timeout);
    }

    [Then("the {actorType} {id} is registered as Paused because {reason}")]
    public async Task ThenPausedBecause(Type actorType, Guid id, string reason)
    {
        var snapshot = await theRegistry.FindAsync(UriOf(actorType, id));
        SpecAssert.Fact(snapshot != null, "the actor has a row in the registry");
        if (snapshot == null) return;

        SpecAssert.Check("status", snapshot.Record.Status, ActorStatus.Paused);
        SpecAssert.Check("reason", snapshot.Record.PausedReason, reason);
    }

    [When("the {actorType} {id} has sat idle long enough to be dropped from memory")]
    public async Task WhenIdleLongEnoughToBeDropped(Type actorType, Guid id)
    {
        await SpecAssert.EventuallyAsync("held in memory", () => isInMemory(actorType, id), false, timeout: Timeout);
    }

    // ---- the device's own state -------------------------------------------------------------------

    [Then("the device {id} has run {count} health check(s)")]
    public async Task ThenHealthChecks(Guid id, int count)
    {
        var device = await storedReminderActorAsync<Device>(id);
        SpecAssert.Fact(device != null, "the device is stored");
        if (device != null) SpecAssert.Check("count", device.HealthChecks, count);
    }

    [Then("the device {id} is marked offline")]
    public async Task ThenDeviceIsOffline(Guid id)
    {
        var device = await storedReminderActorAsync<Device>(id);
        SpecAssert.Fact(device != null, "the device is stored");
        if (device != null) SpecAssert.Check("offline", device.Offline, true);
    }

    [Then("the device {id} is not marked offline")]
    public async Task ThenDeviceIsNotOffline(Guid id)
    {
        var device = await storedReminderActorAsync<Device>(id);
        SpecAssert.Fact(device != null, "the device is stored");
        if (device != null) SpecAssert.Check("offline", device.Offline, false);
    }

    private async Task<string> readingsHandledByAsync(Guid id)
    {
        var device = await storedReminderActorAsync<Device>(id);
        return string.Join(", ", (device?.Readings ?? []).Select(x => x.ToString(CultureInfo.InvariantCulture)));
    }

    [Then("the device {id} has handled the readings {readings}, in that order")]
    public async Task ThenDeviceHandledReadings(Guid id, string readings)
    {
        // A message a paused device was holding may still be on its way back to it
        await SpecAssert.EventuallyAsync("readings", () => readingsHandledByAsync(id), readings, timeout: Timeout);
    }

    [Then("the device {id} has handled no readings")]
    public async Task ThenDeviceHandledNoReadings(Guid id)
    {
        SpecAssert.Check("readings", await readingsHandledByAsync(id), "");
    }

    // ---- the subscription's own state ---------------------------------------------------------------

    [Then("the subscription {id} has been billed {count} time(s)")]
    public async Task ThenBilled(Guid id, int count)
    {
        var subscription = await storedReminderActorAsync<Subscription>(id);
        SpecAssert.Fact(subscription != null, "the subscription is stored");
        if (subscription != null) SpecAssert.Check("count", subscription.Bills, count);
    }

    [Then("the subscription {id} has been sent {count} statement(s)")]
    public async Task ThenStatementsSent(Guid id, int count)
    {
        var subscription = await storedReminderActorAsync<Subscription>(id);
        SpecAssert.Fact(subscription != null, "the subscription is stored");
        if (subscription != null) SpecAssert.Check("count", subscription.Statements, count);
    }

    [Then("the subscription {id} is on trial: {onTrial}")]
    public async Task ThenOnTrial(Guid id, bool onTrial)
    {
        var subscription = await storedReminderActorAsync<Subscription>(id);
        SpecAssert.Fact(subscription != null, "the subscription is stored");
        if (subscription != null) SpecAssert.Check("onTrial", subscription.OnTrial, onTrial);
    }
}
