using ActorTests.Backends;
using ActorTests.Specs;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace ActorTests;

// What a slot does about its reminders when the message store fails, or does not answer. The store behind the
// application is real; a call to it fails or waits exactly where a test says so
public class reminders_and_a_failing_message_store : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private const string Schema = "actors_failing_store";
    private static readonly DateTimeOffset Nine = new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider theClock = new(Nine);
    private readonly CapturedLog theLog = new();
    private readonly Guid theId = Guid.NewGuid();
    private IHost _host = null!;
    private InterceptedActorStore theStore = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Boiler>();
                opts.Services.AddSingleton<TimeProvider>(theClock);
                opts.Services.AddSingleton<ILoggerProvider>(theLog);

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<Boiler>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "boilers", 1));

                    // Only a test delivers a reminder
                    actors.ReminderPollingTime = 1.Hours();
                });
            }).StartAsync();

        await _host.ResetResourceState();
        await sendAsync(new InstallBoiler(theId));

        theStore = InterceptedActorStore.Around(_host);
    }

    public async ValueTask DisposeAsync()
    {
        theStore.Dispose();
        await _host.StopAsync();
        _host.Dispose();
    }

    private string theUri => $"actor://boiler/{theId}";
    private ActorRuntime theActors => _host.GetRuntime().ActorRuntime()!;
    private ActorSlot theSlot => theActors.AllSlots().Single();

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private static CancellationToken theToken => TestContext.Current.CancellationToken;

    private async Task stopTheSlotAsync() =>
        await _host.GetRuntime().Endpoints.StopListenerAsync(theSlot.External, theToken);

    private async Task startTheSlotAsync()
    {
        await _host.GetRuntime().Endpoints.StartListenerAsync(theSlot.External, theToken);
        await theSlot.Loaded.WaitAsync(30.Seconds(), theToken);
    }

    private static Func<Task> unreachable => () => Task.FromException(new TimeoutException("The database is unreachable"));

    private DateTimeOffset? inMemory(string name) => theSlot.Reminders.Find(theUri, name)?.NextDue;

    // ---- GH-7111: a slot that cannot read its reminders when it starts ------------------------

    [Fact]
    public async Task they_are_read_again_until_they_can_be_and_only_the_first_failure_is_an_error()
    {
        await stopTheSlotAsync();
        theStore.BeforeLoadingReminders = unreachable;

        // The slot goes to work without them
        await startTheSlotAsync();
        theSlot.Reminders.Count.ShouldBe(0);

        // By now three attempts have failed
        await Poll.UntilAsync(() => theStore.Loads >= 4, 30.Seconds());
        theLog.Count(LogLevel.Error, "Could not load the actor reminders").ShouldBe(1);
        theLog.Count(LogLevel.Warning, "Could not load the actor reminders").ShouldBe(0);

        theStore.BeforeLoadingReminders = () => Task.CompletedTask;

        await Poll.UntilAsync(() => theSlot.Reminders.Count == 1, 60.Seconds());
        inMemory("inspect").ShouldBe(Nine.AddMinutes(10));
    }

    [Fact]
    public async Task what_changes_between_the_failure_and_the_attempt_that_succeeds_wins()
    {
        await stopTheSlotAsync();
        theStore.BeforeLoadingReminders = unreachable;
        await startTheSlotAsync();

        // The next attempt reads the rows, and its answer is still on its way
        var read = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        theStore.AfterLoadingReminders = async () =>
        {
            read.TrySetResult();
            await answer.Task;
        };
        theStore.BeforeLoadingReminders = () => Task.CompletedTask;
        await read.Task.WaitAsync(30.Seconds(), theToken);

        await sendAsync(new InspectBoilerIn(theId, 45));
        answer.SetResult();

        await Poll.UntilAsync(() => theSlot.Ownership!.RemindersLoaded.IsCompleted, 30.Seconds());
        inMemory("inspect").ShouldBe(Nine.AddMinutes(45));
    }

    // Read by the slot before the message storage was reset, so they are of rows that are gone
    [Fact]
    public async Task what_was_read_before_the_storage_was_cleared_is_not_used()
    {
        await stopTheSlotAsync();
        theStore.BeforeLoadingReminders = unreachable;
        await startTheSlotAsync();

        var read = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        theStore.AfterLoadingReminders = async () =>
        {
            read.TrySetResult();
            await answer.Task;
        };
        theStore.BeforeLoadingReminders = () => Task.CompletedTask;
        await read.Task.WaitAsync(30.Seconds(), theToken);

        await _host.ResetResourceState(theToken);
        answer.SetResult();

        await Poll.UntilAsync(() => theSlot.Ownership!.RemindersLoaded.IsCompleted, 30.Seconds());
        theSlot.Reminders.Count.ShouldBe(0);
    }

    [Fact]
    public async Task a_slot_that_was_given_up_does_not_try_again()
    {
        await stopTheSlotAsync();
        theStore.BeforeLoadingReminders = unreachable;
        await startTheSlotAsync();
        var ownership = theSlot.Ownership!;

        await stopTheSlotAsync();

        // The wait for its next attempt ended with the slot
        ownership.RemindersLoaded.IsCompleted.ShouldBeTrue();
        theSlot.Reminders.Count.ShouldBe(0);
    }

    // The attempt was out when this node gave the slot up, and the store answers once the slot has started here again
    [Fact]
    public async Task an_answer_to_a_slot_that_was_given_up_does_not_reach_its_next_start()
    {
        await stopTheSlotAsync();
        theStore.BeforeLoadingReminders = unreachable;
        await startTheSlotAsync();

        var read = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        theStore.AfterLoadingReminders = async () =>
        {
            read.TrySetResult();
            await answer.Task;
        };
        theStore.BeforeLoadingReminders = () => Task.CompletedTask;
        await read.Task.WaitAsync(30.Seconds(), theToken);
        var earlier = theSlot.Ownership!;

        await stopTheSlotAsync();

        // Another node owned the slot meanwhile, and moved the reminder on. This start cannot read its reminders either
        await theActors.Store.ApplyReminderChangesAsync([
            ActorReminderChange.Replace((await theActors.Store.RemindersForAsync(theUri, theToken)).Single() with
            {
                NextDue = Nine.AddMinutes(45)
            })
        ], theToken);

        var secondAttempt = new TaskCompletionSource();
        theStore.AfterLoadingReminders = () => Task.CompletedTask;
        theStore.BeforeLoadingReminders = () => secondAttempt.Task;
        await _host.GetRuntime().Endpoints.StartListenerAsync(theSlot.External, theToken);

        answer.SetResult();
        await Poll.UntilAsync(() => earlier.RemindersLoaded.IsCompleted, 30.Seconds());
        theSlot.Reminders.Count.ShouldBe(0);

        secondAttempt.SetResult();
        await theSlot.Loaded.WaitAsync(30.Seconds(), theToken);
        inMemory("inspect").ShouldBe(Nine.AddMinutes(45));
    }

    [Fact]
    public void the_wait_between_attempts_doubles_up_to_half_a_minute()
    {
        Enumerable.Range(1, 9).Select(x => ActorSlotOwnership.ReminderLoadDelay(x).TotalSeconds)
            .ShouldBe([0.5, 1, 2, 4, 8, 16, 30, 30, 30]);

        ActorSlotOwnership.ReminderLoadDelay(int.MaxValue).ShouldBe(30.Seconds());
    }

    // ---- GH-7112: a skipped occurrence is saved in the background -----------------------------

    [Fact]
    public async Task a_skipped_occurrence_counts_as_in_flight_until_it_is_saved()
    {
        var save = new TaskCompletionSource();
        theStore.BeforeApplyingChanges = () => save.Task;

        // The boiler has to be inspected within five minutes of the time
        theClock.SetUtcNow(Nine.AddHours(1));
        theActors.FireDueReminders().ShouldBe(0);

        inMemory("inspect").ShouldBeNull();
        theActors.HasRemindersInFlight().ShouldBeTrue();

        save.SetResult();
        await Poll.UntilAsync(() => !theActors.HasRemindersInFlight(), 30.Seconds());
        (await theActors.Store.RemindersForAsync(theUri, theToken)).ShouldBeEmpty();
    }

    [Fact]
    public async Task so_does_reading_the_reminders_again_when_another_node_was_first()
    {
        var stored = (await theActors.Store.RemindersForAsync(theUri, theToken)).Single();
        await theActors.Store.ApplyReminderChangesAsync(
            [ActorReminderChange.Replace(stored with { NextDue = Nine.AddDays(1) })], theToken);

        var reading = new TaskCompletionSource();
        var answer = new TaskCompletionSource();
        theStore.BeforeReadingAnActorsReminders = async () =>
        {
            reading.TrySetResult();
            await answer.Task;
        };

        theClock.SetUtcNow(Nine.AddHours(1));
        theActors.FireDueReminders();

        await reading.Task.WaitAsync(30.Seconds(), theToken);
        theActors.HasRemindersInFlight().ShouldBeTrue();

        answer.SetResult();
        await Poll.UntilAsync(() => !theActors.HasRemindersInFlight(), 30.Seconds());
        inMemory("inspect").ShouldBe(Nine.AddDays(1));
    }

    [Fact]
    public async Task a_save_that_fails_is_not_in_flight_any_more()
    {
        theStore.BeforeApplyingChanges = unreachable;

        theClock.SetUtcNow(Nine.AddHours(1));
        theActors.FireDueReminders();

        await Poll.UntilAsync(() => !theActors.HasRemindersInFlight(), 30.Seconds());
        theLog.Count(LogLevel.Warning, "Could not save the skipped occurrence").ShouldBe(1);
    }

    [Fact]
    public async Task a_store_that_does_not_answer_cannot_keep_it_in_flight_for_good()
    {
        var never = new TaskCompletionSource();
        var time = new FakeTimeProvider(Nine);
        var reminders = new ActorSlotReminders(() => time.GetUtcNow());
        reminders.Load([(await theActors.Store.RemindersForAsync(theUri, theToken)).Single()]);
        var due = reminders.TakeDue(Nine.AddHours(1)).Single();
        reminders.ReplaceSkipped(due, null, true).ShouldBeTrue();

        var saved = reminders.SavedAsync(never.Task, ActorSlotOwnership.SkippedSaveLimit, time);
        time.Advance(ActorSlotOwnership.SkippedSaveLimit - 1.Milliseconds());
        reminders.AnyInFlight.ShouldBeTrue();

        time.Advance(1.Milliseconds());
        await saved.WaitAsync(30.Seconds(), theToken);
        reminders.AnyInFlight.ShouldBeFalse();
    }
}

public record InstallBoiler([property: SagaIdentity] Guid BoilerId);

public record InspectBoilerIn([property: SagaIdentity] Guid BoilerId, int Minutes);

public class InspectBoiler;

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("boiler")]
public class Boiler : Actor
{
    public Guid Id { get; set; }
    public int Inspections { get; set; }

    public static Boiler Start(InstallBoiler command, TimeProvider time)
    {
        var boiler = new Boiler { Id = command.BoilerId };
        boiler.inspectAt(time.GetUtcNow().AddMinutes(10));
        return boiler;
    }

    public void Handle(InspectBoilerIn command, TimeProvider time) =>
        inspectAt(time.GetUtcNow().AddMinutes(command.Minutes));

    public void Handle(InspectBoiler inspect) => Inspections++;

    private void inspectAt(DateTimeOffset time) => ScheduleReminder("inspect", new InspectBoiler(), time,
        new ActorReminderPolicy { DeliverWithin = TimeSpan.FromMinutes(5) });
}
