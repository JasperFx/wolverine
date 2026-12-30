using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Runtime;
using Wolverine.Tracking;

namespace ActorTests.Specs;

/// <summary>
///     GH-6944. The application of <see cref="ActorSpecHost" /> with one slot, which keeps at most three actors in memory.
///     One slot, so every actor of a specification shares it
/// </summary>
public class LoadedLimitSpecHost : ActorSpecHost
{
    public const int Limit = 3;

    protected override string Schema => "actor_specs_limit";

    protected override int Slots => 1;

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.MaxLoadedActorsPerSlot = Limit;
    }
}

/// <summary>The steps of the specifications about a limit, on an application whose actors share one slot</summary>
public abstract class LoadedLimitSpec(LoadedLimitSpecHost app) : ActorSpec(app), IAsyncLifetime
{
    // There is one slot, so any actor's will do
    private readonly Guid anyDevice = Guid.NewGuid();

    // Every specification here counts the actors of the one slot, so each one starts with none
    public async ValueTask InitializeAsync()
    {
        await App.Host.ResetResourceState();

        // A slot that starts again forgets what it held, and loads nothing from the emptied registry
        await restartTheSlotListenerAsync(anyDevice);
        await theSlot.Loaded;
    }

    public async ValueTask DisposeAsync()
    {
        _restoreEagerLoad?.Invoke();
        theRuntime.ActorRuntime()!.Options.MaxLoadedActorsPerSlot = LoadedLimitSpecHost.Limit;
        await CleanUpLongRunningWorkAsync();
    }

    // The slot saves a dropped actor's status after it has dropped the copy in memory, and both happen in the background
    protected override Task checkStatusAsync(Uri actor, string expected) =>
        SpecAssert.EventuallyAsync("status", () => statusOfAsync(actor), expected, timeout: Timeout);

    private protected ActorSlot theSlot => mailboxSlotOf(typeof(Device), anyDevice);

    // ---- steps -----------------------------------------------------------------------------

    [Given("the devices {ids} each handled the reading 20.5, one minute apart, in that order")]
    public Task GivenDevicesHandledAReadingAMinuteApart(params Guid[] ids) => readingsAMinuteApartAsync(ids);

    [When("the devices {ids} each handle the reading 20.5, one minute apart, in that order")]
    public Task WhenDevicesHandledAReadingAMinuteApart(params Guid[] ids) => readingsAMinuteApartAsync(ids);

    private async Task readingsAMinuteApartAsync(Guid[] ids)
    {
        var clock = BobcatClock.Controllable();
        foreach (var id in ids)
        {
            clock.SetUtcNow(clock.GetUtcNow().AddMinutes(1));
            await GivenReceived(new RegisterDevice(id));
            await GivenReceived(new DeviceReading(id, 20.5));
        }
    }

    [Given("the reading {value} is waiting in the device {id}'s mailbox")]
    public async Task GivenDeviceReadingWaiting(double value, Guid id)
    {
        await App.Host.MessageBus().SendAsync(new DeviceReading(id, value));
        await SpecAssert.EventuallyAsync("waiting in the mailbox", () => queueOf(typeof(Device), id), 1, timeout: Timeout);
    }

    // A slot that runs one actor at a time loads no other actor while one is waiting, so the limit comes down instead
    [When("the slot may keep {limit} actors in memory from now on, and looks at its limit")]
    public void WhenTheLimitComesDownTo(int limit)
    {
        theRuntime.ActorRuntime()!.Options.MaxLoadedActorsPerSlot = limit;
        theSlot.RequestLimitCheck();
    }

    [Given("the application's actors are not loaded as their slot starts (EagerLoad = false)")]
    public void GivenTheEagerLoadIsTurnedOff()
    {
        var options = theRuntime.ActorRuntime()!.Options;
        options.EagerLoad = false;
        _restoreEagerLoad = () => options.EagerLoad = true;
    }

    private Action? _restoreEagerLoad;

    [Given("the device {id} was dropped from memory by the limit")]
    public Task GivenNoLongerHeldInMemory(Guid id) => ThenNoLongerHeldInMemory(id);

    [Given("the devices {ids} are registered as active, last active in that order")]
    public async Task GivenRegisteredActiveInThisOrderOfActivity(params Guid[] ids)
    {
        var store = theRuntime.Storage.Actors;
        var at = Elapsed.At("10:00");
        foreach (var id in ids)
        {
            at = at.AddMinutes(1);
            await store.SetStatusAsync(UriOf(typeof(Device), id).ToString(), ActorStatus.Active, at, CancellationToken.None);
        }
    }

    [Given("the listener of the device {id}'s slot was stopped, and started again")]
    public Task GivenTheSlotRestarted(Guid id) => WhenTheSlotListenerStopsAndStarts(id);

    // The slot drops actors in the background, right after the one that put it over its limit came into memory
    [Then("the device {id} is no longer held in memory")]
    public async Task ThenNoLongerHeldInMemory(Guid id) =>
        await SpecAssert.EventuallyAsync("held in memory", () => isInMemory(typeof(Device), id), false, timeout: Timeout);

    [Then("the devices held in memory are {ids}, and no others")]
    public async Task ThenOnlyTheseAreHeldInMemory(params Guid[] ids)
    {
        string loaded() => theSlot.Activations.Where(x => x.IsLoaded).Select(x => x.ActorUri).Order().Join(", ");
        var expected = ids.Select(id => UriOf(typeof(Device), id).ToString()).Order().Join(", ");

        // The eager load, and the drops, run in the background
        await theSlot.Loaded;
        await SpecAssert.EventuallyAsync("held in memory", loaded, expected, timeout: Timeout);
    }

    [Then("the passivation is counted with the reason {reason}")]
    public async Task ThenPassivationCountedAs(PassivationReasons passivations, string reason) =>
        await SpecAssert.EventuallyAsync("passivation reasons", () => passivations.Reasons.Contains(reason), true,
            timeout: Timeout);
}

[BobcatFeature("A limit on the actors a slot keeps in memory")]
[Collection<HostOf<a_limit_on_loaded_actors, LoadedLimitSpecHost>>]
public abstract class a_limit_on_loaded_actors(LoadedLimitSpecHost app) : LoadedLimitSpec(app)
{
    private const string TheLongestIdleIsDropped =
        "A slot at its limit drops the actor that has been idle the longest";

    private const string ABusyOrPausedActorIsKept =
        "An actor that is running, has messages waiting or is paused is never dropped by the limit";

    private readonly Guid deviceA = Guid.NewGuid();
    private readonly Guid deviceB = Guid.NewGuid();
    private readonly Guid deviceC = Guid.NewGuid();
    private readonly Guid deviceD = Guid.NewGuid();
    private readonly Guid deviceE = Guid.NewGuid();
    private readonly Guid theReindex = Guid.NewGuid();

    [BobcatRule(TheLongestIdleIsDropped)]
    public class the_longest_idle_is_dropped(LoadedLimitSpecHost app) : a_limit_on_loaded_actors(app)
    {
        [BobcatSpec]
        public async Task the_least_recently_active_actor_is_dropped_at_the_limit()
        {
            await GivenDevicesHandledAReadingAMinuteApart(deviceA, deviceB, deviceC);

            await WhenReceived(new RegisterDevice(deviceD));

            await ThenNoLongerHeldInMemory(deviceA);
            ThenInMemory(typeof(Device), deviceB);
            ThenInMemory(typeof(Device), deviceC);
            ThenInMemory(typeof(Device), deviceD);
            await ThenRegisteredAs(typeof(Device), deviceA, ActorStatus.Passivated);
        }

        [BobcatSpec]
        public async Task a_slot_of_12_actors_with_a_limit_of_3_keeps_the_3_most_recently_active()
        {
            var devices = Enumerable.Range(0, 12).Select(_ => Guid.NewGuid()).ToArray();

            await WhenDevicesHandledAReadingAMinuteApart(devices);

            await ThenOnlyTheseAreHeldInMemory(devices[^3..]);
        }

        [BobcatSpec]
        public async Task an_actor_dropped_by_the_limit_is_loaded_again_by_its_next_message()
        {
            await GivenDevicesHandledAReadingAMinuteApart(deviceA, deviceB, deviceC, deviceD);
            await GivenNoLongerHeldInMemory(deviceA);

            await WhenReceived(new DeviceReading(deviceA, 21.0));

            await ThenDeviceHandledReadings(deviceA, "20.5, 21");
            ThenInMemory(typeof(Device), deviceA);
        }
    }

    [BobcatRule(ABusyOrPausedActorIsKept)]
    public class a_busy_or_paused_actor_is_kept(LoadedLimitSpecHost app) : a_limit_on_loaded_actors(app)
    {
        [BobcatSpec]
        public async Task an_actor_with_a_message_running_is_not_dropped()
        {
            await GivenReceived(new StartReindex(theReindex));
            await GivenStepRunning(theReindex, pages: 5, page: 2);
            await GivenDevicesHandledAReadingAMinuteApart(deviceB, deviceC, deviceD);

            await WhenReceived(new RegisterDevice(deviceE));

            await ThenNoLongerHeldInMemory(deviceB);
            ThenStepStillRunning(typeof(Reindex), theReindex);
            ThenInMemory(typeof(Device), deviceE);
        }

        [BobcatSpec]
        public async Task a_paused_actor_is_not_dropped()
        {
            await GivenDevicesHandledAReadingAMinuteApart(deviceA, deviceB, deviceC);
            await GivenPaused(typeof(Device), deviceA, "INC-4211");

            await WhenReceived(new RegisterDevice(deviceD));

            await ThenNoLongerHeldInMemory(deviceB);
            ThenInMemory(typeof(Device), deviceA);
            await ThenRegisteredAs(typeof(Device), deviceA, ActorStatus.Paused);
        }
    }

    [BobcatRule("A starting slot loads no more actors than its limit, the most recently active first")]
    public class a_starting_slot_loads_up_to_its_limit(LoadedLimitSpecHost app) : a_limit_on_loaded_actors(app)
    {
        [BobcatSpec]
        public async Task a_slot_with_8_registered_actors_and_a_limit_of_3_loads_the_3_most_recent()
        {
            var devices = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid()).ToArray();
            await GivenDevicesHandledAReadingAMinuteApart(devices);
            await GivenRegisteredActiveInThisOrderOfActivity(devices[5], devices[1], devices[7], devices[0], devices[3],
                devices[6], devices[2], devices[4]);

            await WhenTheSlotListenerStopsAndStarts(deviceA);

            await ThenOnlyTheseAreHeldInMemory(devices[6], devices[2], devices[4]);
        }

        [BobcatSpec]
        public async Task an_actor_the_slot_did_not_load_is_loaded_by_its_next_message()
        {
            await GivenDevicesHandledAReadingAMinuteApart(deviceA, deviceB, deviceC, deviceD);
            await GivenRegisteredActiveInThisOrderOfActivity(deviceA, deviceB, deviceC, deviceD);
            await GivenTheSlotRestarted(deviceA);
            ThenNotInMemory(typeof(Device), deviceA);

            await WhenReceived(new DeviceReading(deviceA, 21.0));

            await ThenDeviceHandledReadings(deviceA, "20.5, 21");
            ThenInMemory(typeof(Device), deviceA);
        }
    }

    [BobcatRule("An actor dropped by the limit keeps its reminders")]
    public class reminders_of_a_dropped_actor(LoadedLimitSpecHost app) : a_limit_on_loaded_actors(app)
    {
        [BobcatSpec]
        public async Task a_dropped_actors_reminder_still_fires_and_loads_it_again()
        {
            GivenTheClockReads("09:00");
            await GivenDevicesHandledAReadingAMinuteApart(deviceA, deviceB, deviceC, deviceD);
            await GivenNoLongerHeldInMemory(deviceA);

            await WhenElapsed("15 minutes");

            await ThenDeviceIsOffline(deviceA);
            ThenInMemory(typeof(Device), deviceA);
        }
    }

    [BobcatRule("A passivation caused by the limit is counted apart from an idle one and a requested one")]
    public class how_a_drop_is_counted(LoadedLimitSpecHost app) : a_limit_on_loaded_actors(app)
    {
        [BobcatSpec]
        public async Task the_limit_shows_as_its_own_reason_on_the_passivation_count()
        {
            using var passivations = new PassivationReasons();
            await GivenDevicesHandledAReadingAMinuteApart(deviceA, deviceB, deviceC);

            await WhenReceived(new RegisterDevice(deviceD));

            await ThenPassivationCountedAs(passivations, "limit");
        }
    }

    [BobcatRule("With the eager load turned off, a starting slot loads none of its actors, and each one is loaded by its first message")]
    public class without_the_eager_load(LoadedLimitSpecHost app) : a_limit_on_loaded_actors(app)
    {
        [BobcatSpec]
        public async Task a_slot_without_the_eager_load_loads_each_actor_with_its_first_message()
        {
            await GivenDevicesHandledAReadingAMinuteApart(deviceA, deviceB);
            GivenTheEagerLoadIsTurnedOff();
            await GivenTheSlotRestarted(deviceA);

            await WhenReceived(new DeviceReading(deviceA, 21.0));

            ThenInMemory(typeof(Device), deviceA);
            ThenNotInMemory(typeof(Device), deviceB);
            await ThenDeviceHandledReadings(deviceA, "20.5, 21");
        }
    }
}

/// <summary>The reasons of the actor passivations counted while it listens</summary>
public sealed class PassivationReasons : IDisposable
{
    private readonly MeterListener _listener;
    private readonly ConcurrentBag<string> _reasons = [];

    public PassivationReasons()
    {
        _listener = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == MetricsConstants.MeterName && instrument.Name == MetricsConstants.ActorPassivations)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            }
        };

        _listener.SetMeasurementEventCallback<int>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
            {
                if (tag.Key == MetricsConstants.ActorPassivationReasonKey && tag.Value is string reason) _reasons.Add(reason);
            }
        });
        _listener.Start();
    }

    public IReadOnlyCollection<string> Reasons => _reasons.ToArray();

    public void Dispose() => _listener.Dispose();
}

/// <summary>The application of <see cref="LoadedLimitSpecHost" />, whose one slot runs one actor at a time</summary>
public class OneActorAtATimeSpecHost : LoadedLimitSpecHost
{
    protected override string Schema => "actor_specs_limit_waiting";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        base.ConfigureActors(opts, actors);
        actors.MaxConcurrentActorsPerSlot = 1;
    }
}

[BobcatFeature("A limit on the actors a slot keeps in memory, and an actor with messages waiting")]
[BobcatRule("An actor that has messages waiting is never dropped by the limit, however long it has been idle")]
[Collection<HostOf<an_actor_with_messages_waiting, OneActorAtATimeSpecHost>>]
public class an_actor_with_messages_waiting(OneActorAtATimeSpecHost app) : LoadedLimitSpec(app)
{
    private readonly Guid theWaitingDevice = Guid.NewGuid();
    private readonly Guid theIdleDevice = Guid.NewGuid();
    private readonly Guid theBusyPump = Guid.NewGuid();

    [BobcatSpec]
    public async Task an_actor_with_messages_waiting_is_not_dropped()
    {
        // The waiting device handled its last message first, so it would be the first to go
        await GivenDevicesHandledAReadingAMinuteApart(theWaitingDevice, theIdleDevice);
        await GivenPump(theBusyPump);
        await GivenPumpBusy(theBusyPump, 1.0);
        await GivenDeviceReadingWaiting(21.0, theWaitingDevice);

        // A busy actor's copy is with its handler and does not count, so the two devices are one too many
        WhenTheLimitComesDownTo(1);

        await ThenNoLongerHeldInMemory(theIdleDevice);
        ThenInMemory(typeof(Device), theWaitingDevice);
    }
}
