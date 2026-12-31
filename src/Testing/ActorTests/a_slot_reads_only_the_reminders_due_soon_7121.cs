using ActorTests.Backends;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RDBMS;
using Wolverine.Tracking;
using Wolverine.Util;

namespace ActorTests;

// GH-7121. The owner of a slot read all of the slot's reminders again every ReminderReloadTime (GH-7109), also the ones due
// in weeks. It reads only the ones due within two intervals now, and keeps the later ones it took over when it started.
// The other writer is played by what it does to the message store. The application's clock reads 2027 while the database's
// does not, so every test here also shows that the window is measured on the application's clock
public class a_slot_reads_only_the_reminders_due_soon_7121 : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private const string Schema = "actors_due_soon";
    private static readonly DateTimeOffset Nine = new(2027, 3, 1, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider theClock = new(Nine);
    private readonly Guid theId = Guid.NewGuid();
    private IHost _host = null!;
    private InterceptedActorStore theStore = null!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    // Read again every hour, so the slot reads the reminders due within two hours. Only a test polls
    private async Task startAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Boiler>();
                opts.Services.AddSingleton<TimeProvider>(theClock);

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<Boiler>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "boilers", 1));
                    actors.ReminderPollingTime = 1.Hours();
                    actors.ReminderReloadTime = 1.Hours();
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

    // The clock moves to the hour, and the slot is polled there, as the application's own poll would
    private async Task theSlotReadsAgainAtAsync(int hoursPastNine)
    {
        theClock.SetUtcNow(Nine.AddHours(hoursPastNine));
        (await theSlot.Ownership!.ReloadRemindersIfDueAsync(theToken)).ShouldBeTrue();
    }

    private async Task anotherWriterAsync(params ActorReminderChange[] changes) =>
        await _host.GetRuntime().Storage.Actors.ApplyReminderChangesAsync(changes, theToken);

    private async Task anotherWriterMovesTheInspectionToAsync(DateTimeOffset due)
    {
        var stored = (await theActors.Store.RemindersForAsync(theUri, theToken)).Single();
        await anotherWriterAsync(ActorReminderChange.Replace(stored with { NextDue = due }));
    }

    // A one-time reminder of the boiler, as another node writes it
    private ActorReminder aService(DateTimeOffset due, string name = "service") => new()
    {
        ActorUri = theUri,
        Name = name,
        Alias = "boiler",
        PlacementHash = ActorIdentity.PlacementHash(theUri),
        MessageType = typeof(InspectBoiler).ToMessageTypeName(),
        Body = "{}",
        NextDue = due
    };

    [Fact]
    public async Task it_reads_only_the_reminders_due_within_two_intervals()
    {
        await startAsync();

        await theSlotReadsAgainAtAsync(1);

        theStore.Loads.ShouldBe(1);
        theStore.FullLoads.ShouldBe(0);
        theStore.LastDueBy.ShouldBe(Nine.AddHours(3));
    }

    [Fact]
    public void the_window_is_two_intervals_or_one_and_a_poll_when_a_poll_is_longer()
    {
        ActorSlotOwnership.ReminderReloadDueBy(Nine, 1.Minutes(), 1.Seconds()).ShouldBe(Nine.AddMinutes(2));
        ActorSlotOwnership.ReminderReloadDueBy(Nine, 1.Minutes(), 1.Hours()).ShouldBe(Nine.AddMinutes(61));
        ActorSlotOwnership.ReminderReloadDueBy(DateTimeOffset.MaxValue.AddDays(-1), 365.Days(), 1.Seconds())
            .ShouldBe(DateTimeOffset.MaxValue);
    }

    [Fact]
    public async Task a_reminder_this_node_scheduled_for_tomorrow_stays_in_memory()
    {
        await startAsync();
        await sendAsync(new InspectBoilerIn(theId, 24 * 60));

        await theSlotReadsAgainAtAsync(1);
        await theSlotReadsAgainAtAsync(2);

        inMemory("inspect").ShouldBe(Nine.AddDays(1));
    }

    [Fact]
    public async Task a_reminder_another_writer_scheduled_far_ahead_is_read_before_it_comes_due_and_fires_on_time()
    {
        await startAsync();
        await anotherWriterAsync(ActorReminderChange.Delete(theUri, "inspect"),
            ActorReminderChange.Replace(aService(Nine.AddHours(5).AddMinutes(30))));

        for (var hour = 1; hour <= 3; hour++)
        {
            await theSlotReadsAgainAtAsync(hour);
            inMemory("service").ShouldBeNull();
        }

        // 13:00 reads up to 15:00
        await theSlotReadsAgainAtAsync(4);
        inMemory("service").ShouldBe(Nine.AddHours(5).AddMinutes(30));

        theClock.SetUtcNow(Nine.AddHours(5).AddMinutes(30));
        theActors.FireDueReminders().ShouldBe(1);
    }

    [Fact]
    public async Task a_reminder_another_writer_moved_past_the_window_leaves_memory_and_fires_at_its_new_time()
    {
        await startAsync();
        await sendAsync(new InspectBoilerIn(theId, 120));
        await anotherWriterMovesTheInspectionToAsync(Nine.AddHours(5));

        // 10:00 reads up to 12:00, and the inspection the slot holds for 11:00 does not come back
        await theSlotReadsAgainAtAsync(1);
        inMemory("inspect").ShouldBeNull();

        theClock.SetUtcNow(Nine.AddHours(2));
        theActors.FireDueReminders().ShouldBe(0);

        await theSlotReadsAgainAtAsync(2);
        inMemory("inspect").ShouldBeNull();

        await theSlotReadsAgainAtAsync(3);
        inMemory("inspect").ShouldBe(Nine.AddHours(5));

        theClock.SetUtcNow(Nine.AddHours(5));
        theActors.FireDueReminders().ShouldBe(1);
    }

    [Fact]
    public async Task a_reminder_another_writer_deleted_far_ahead_leaves_memory_before_it_would_have_fired()
    {
        await startAsync();
        await sendAsync(new InspectBoilerIn(theId, 4 * 60 + 30));
        await anotherWriterAsync(ActorReminderChange.Delete(theUri, "inspect"));

        // Not asked for yet, so not known to be gone
        await theSlotReadsAgainAtAsync(1);
        await theSlotReadsAgainAtAsync(2);
        inMemory("inspect").ShouldBe(Nine.AddMinutes(4 * 60 + 30));

        // 12:00 reads up to 14:00
        await theSlotReadsAgainAtAsync(3);
        inMemory("inspect").ShouldBeNull();

        theClock.SetUtcNow(Nine.AddMinutes(4 * 60 + 30));
        theActors.FireDueReminders().ShouldBe(0);
    }

    // The node that wrote it is five minutes behind, and meant it to fire in two of its minutes: three minutes ago here
    [Fact]
    public async Task a_reminder_written_due_in_the_past_by_a_node_whose_clock_is_behind_is_read_and_fires_at_once()
    {
        await startAsync();
        await anotherWriterAsync(ActorReminderChange.Delete(theUri, "inspect"),
            ActorReminderChange.Replace(aService(Nine.AddHours(1).AddMinutes(-3))));

        await theSlotReadsAgainAtAsync(1);

        inMemory("service").ShouldBe(Nine.AddHours(1).AddMinutes(-3));
        theActors.FireDueReminders().ShouldBe(1);
    }

    // The first service is due before the read at 11:00 ends, and the second one is first asked for by that read. It
    // fails, and neither fires late. Without the second interval of the window the first one would have been asked for at
    // 11:00 only, and been read at 12:00, half an hour late
    [Fact]
    public async Task one_failed_read_does_not_make_a_reminder_late()
    {
        await startAsync();
        await anotherWriterAsync(ActorReminderChange.Delete(theUri, "inspect"),
            ActorReminderChange.Replace(aService(Nine.AddMinutes(150), "first")),
            ActorReminderChange.Replace(aService(Nine.AddMinutes(210), "second")));

        await theSlotReadsAgainAtAsync(1);
        inMemory("first").ShouldBe(Nine.AddMinutes(150));
        inMemory("second").ShouldBeNull();

        theStore.BeforeLoadingReminders = () => Task.FromException(new TimeoutException("The database is unreachable"));
        await theSlotReadsAgainAtAsync(2);
        theStore.BeforeLoadingReminders = () => Task.CompletedTask;

        theClock.SetUtcNow(Nine.AddMinutes(150));
        theActors.FireDueReminders().ShouldBe(1);

        await theSlotReadsAgainAtAsync(3);
        inMemory("second").ShouldBe(Nine.AddMinutes(210));

        theClock.SetUtcNow(Nine.AddMinutes(210));
        theActors.FireDueReminders().ShouldBe(1);
    }

    // The node that takes a slot over reads all of its reminders, so it holds the later ones too
    [Fact]
    public async Task a_slot_that_starts_again_reads_all_of_its_reminders()
    {
        await startAsync();
        await anotherWriterAsync(ActorReminderChange.Replace(aService(Nine.AddDays(7))));

        await theSlotReadsAgainAtAsync(1);
        inMemory("service").ShouldBeNull();
        theStore.FullLoads.ShouldBe(0);

        await _host.GetRuntime().Endpoints.StopListenerAsync(theSlot.External, theToken);
        await _host.GetRuntime().Endpoints.StartListenerAsync(theSlot.External, theToken);
        await theSlot.Ownership!.RemindersLoaded.WaitAsync(30.Seconds(), theToken);

        theStore.FullLoads.ShouldBe(1);
        inMemory("service").ShouldBe(Nine.AddDays(7));
        inMemory("inspect").ShouldBe(Nine.AddMinutes(10));
    }
}
