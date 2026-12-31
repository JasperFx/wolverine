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
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace ActorTests;

// GH-7109. A slot used to read its reminders once, when it started, and never found what another writer did to them after
// that. Its owner reads them again about once a minute. The other writer is played by what it does to the message store
public class a_slot_reads_its_reminders_again_7109 : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private const string Schema = "actors_reload";
    private static readonly DateTimeOffset Nine = new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider theClock = new(Nine);
    private readonly CapturedLog theLog = new();
    private readonly Guid theId = Guid.NewGuid();
    private IHost _host = null!;
    private InterceptedActorStore theStore = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    private async Task startAsync(Action<ActorOptions>? configure = null)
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

                    // Only a test makes the slot look for due reminders, and ask whether it is time to read them again
                    actors.ReminderPollingTime = 1.Hours();
                    configure?.Invoke(actors);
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

    private DateTimeOffset? inMemory(string name) => theSlot.Reminders.Find(theUri, name)?.NextDue;

    private Task<bool> theSlotIsPolledAsync() => theSlot.Ownership!.ReloadRemindersIfDueAsync(theToken);

    private async Task anotherWriterAsync(params ActorReminderChange[] changes) =>
        await _host.GetRuntime().Storage.Actors.ApplyReminderChangesAsync(changes, theToken);

    private async Task anotherWriterMovesTheInspectionToAsync(DateTimeOffset due)
    {
        var stored = (await theActors.Store.RemindersForAsync(theUri, theToken)).Single();
        await anotherWriterAsync(ActorReminderChange.Replace(stored with { NextDue = due }));
    }

    // The rows are read, and their answer is on its way until the test says so
    private (Task Read, TaskCompletionSource Answer) holdTheAnswer()
    {
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        theStore.AfterLoadingReminders = async () =>
        {
            read.TrySetResult();
            await answer.Task;
        };

        return (read.Task.WaitAsync(30.Seconds(), theToken), answer);
    }

    // Nothing here but the application's own polls, with every setting for reading them again at its default
    [Fact]
    public async Task by_default_a_reminder_another_writer_moved_fires_within_a_minute()
    {
        await startAsync(actors => actors.ReminderPollingTime = 50.Milliseconds());
        await anotherWriterMovesTheInspectionToAsync(Nine.AddMinutes(1));

        theClock.Advance(1.Minutes());

        await Poll.UntilAsync(async () => (await theActors.Store.RemindersForAsync(theUri, theToken)).Count == 0, 30.Seconds());
        theSlot.Reminders.Count.ShouldBe(0);
    }

    // GH-7121. A read asks only for the reminders due within two minutes, so the inspection at 09:10 is first asked for,
    // and found to be gone, by a read from 09:08 on: still before it would have fired
    [Fact]
    public async Task by_default_a_reminder_another_writer_deleted_is_gone_before_it_comes_due()
    {
        await startAsync(actors => actors.ReminderPollingTime = 50.Milliseconds());
        await anotherWriterAsync(ActorReminderChange.Delete(theUri, "inspect"));

        theClock.Advance(9.Minutes());

        await Poll.UntilAsync(() => theSlot.Reminders.Count == 0, 30.Seconds());
    }

    [Fact]
    public async Task it_reads_them_once_an_interval()
    {
        await startAsync();

        theClock.Advance(1.Minutes());
        (await theSlotIsPolledAsync()).ShouldBeTrue();
        (await theSlotIsPolledAsync()).ShouldBeFalse();

        theClock.Advance(59.Seconds());
        (await theSlotIsPolledAsync()).ShouldBeFalse();

        theClock.Advance(1.Seconds());
        (await theSlotIsPolledAsync()).ShouldBeTrue();
        theStore.Loads.ShouldBe(2);
    }

    [Fact]
    public async Task slots_that_start_at_the_same_moment_do_not_read_at_the_same_moment()
    {
        await startAsync();

        var moments = new List<DateTimeOffset>();
        for (var i = 0; i < 10; i++)
        {
            await _host.GetRuntime().Endpoints.StopListenerAsync(theSlot.External, theToken);
            await _host.GetRuntime().Endpoints.StartListenerAsync(theSlot.External, theToken);
            moments.Add(theSlot.Ownership!.NextReload);
        }

        moments.Distinct().Count().ShouldBe(10);
        moments.ShouldAllBe(x => x > Nine && x <= Nine.AddMinutes(1));
    }

    [Fact]
    public async Task turned_off_it_reads_them_only_when_it_starts()
    {
        await startAsync(actors => actors.ReminderReloadTime = TimeSpan.Zero);
        await anotherWriterMovesTheInspectionToAsync(Nine.AddMinutes(1));

        theClock.Advance(1.Days());

        (await theSlotIsPolledAsync()).ShouldBeFalse();
        theStore.Loads.ShouldBe(0);
        inMemory("inspect").ShouldBe(Nine.AddMinutes(10));
    }

    [Fact]
    public async Task what_a_message_changes_while_they_are_read_wins()
    {
        await startAsync();
        var (read, answer) = holdTheAnswer();

        theClock.Advance(1.Minutes());
        var reading = theSlotIsPolledAsync();
        await read;

        await sendAsync(new InspectBoilerIn(theId, 45));
        answer.SetResult();

        (await reading).ShouldBeTrue();
        inMemory("inspect").ShouldBe(Nine.AddMinutes(46));
    }

    // The boiler has to be inspected within five minutes of the time, so this occurrence is skipped, and the message store
    // still has it while that is being saved
    [Fact]
    public async Task a_skipped_occurrence_that_is_still_being_saved_does_not_come_back()
    {
        await startAsync();
        var save = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        theStore.BeforeApplyingChanges = () => save.Task;

        theClock.Advance(1.Hours());
        theActors.FireDueReminders().ShouldBe(0);

        (await theSlotIsPolledAsync()).ShouldBeTrue();
        theStore.Loads.ShouldBe(1);
        inMemory("inspect").ShouldBeNull();

        save.SetResult();
        await Poll.UntilAsync(() => !theActors.HasRemindersInFlight(), 30.Seconds());
        (await theActors.Store.RemindersForAsync(theUri, theToken)).ShouldBeEmpty();
    }

    [Fact]
    public async Task a_slot_that_was_given_up_and_started_again_does_not_use_what_was_read_before()
    {
        await startAsync();
        var (read, answer) = holdTheAnswer();

        theClock.Advance(1.Minutes());
        var reading = theSlotIsPolledAsync();
        await read;

        theStore.AfterLoadingReminders = () => Task.CompletedTask;
        await _host.GetRuntime().Endpoints.StopListenerAsync(theSlot.External, theToken);
        await anotherWriterMovesTheInspectionToAsync(Nine.AddMinutes(45));
        await _host.GetRuntime().Endpoints.StartListenerAsync(theSlot.External, theToken);
        await theSlot.Loaded.WaitAsync(30.Seconds(), theToken);

        answer.SetResult();
        await reading;
        inMemory("inspect").ShouldBe(Nine.AddMinutes(45));
    }

    [Fact]
    public async Task what_was_read_before_the_storage_was_cleared_is_not_used()
    {
        await startAsync();
        var (read, answer) = holdTheAnswer();

        theClock.Advance(1.Minutes());
        var reading = theSlotIsPolledAsync();
        await read;

        await _host.ResetResourceState(theToken);
        answer.SetResult();

        await reading;
        theSlot.Reminders.Count.ShouldBe(0);
    }

    [Fact]
    public async Task while_the_store_is_away_it_goes_on_with_the_ones_it_has_and_says_so_once()
    {
        await startAsync();
        await anotherWriterMovesTheInspectionToAsync(Nine.AddMinutes(45));
        theStore.BeforeLoadingReminders = () => Task.FromException(new TimeoutException("The database is unreachable"));

        for (var i = 0; i < 3; i++)
        {
            theClock.Advance(1.Minutes());
            (await theSlotIsPolledAsync()).ShouldBeTrue();
        }

        inMemory("inspect").ShouldBe(Nine.AddMinutes(10));
        theLog.Count(LogLevel.Warning, "Could not read the actor reminders").ShouldBe(1);

        theStore.BeforeLoadingReminders = () => Task.CompletedTask;
        theClock.Advance(1.Minutes());
        await theSlotIsPolledAsync();
        inMemory("inspect").ShouldBe(Nine.AddMinutes(45));
    }
}
