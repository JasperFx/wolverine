using ActorTests.Specs.EventSourced;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using JasperFx.Core;
using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Postgresql;
using Wolverine.RDBMS;

namespace ActorTests.Specs;

/// <summary>GH-6949. The application of <see cref="ActorSpecHost" /> with ActorOptions.ReloadOnEveryMessage on</summary>
public class ReloadSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_reload";

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.ReloadOnEveryMessage = true;
    }
}

/// <summary>GH-6949. The flights of <see cref="FlightSpecHost" />, with ActorOptions.ReloadOnEveryMessage on</summary>
public class FlightReloadSpecHost : FlightSpecHost
{
    protected override string Schema => "actor_specs_flights_reload";

    protected override void ConfigureActors(ActorOptions actors)
    {
        actors.ReloadOnEveryMessage = true;
    }
}

// GH-6949, part 1. A testing switch: no actor is kept in memory between messages, so a member that is not saved with
// the actor's state is lost by the very next message, in a test, instead of the day a slot moves in production
[BobcatFeature("Reloading an actor for every message")]
[BobcatRule("With the reload switch on, every message runs against the actor freshly loaded from storage")]
public class reloading_an_actor_for_every_message(ReloadSpecHost app) : ActorSpec(app), IClassFixture<ReloadSpecHost>
{
    private readonly Guid theGauge = Guid.NewGuid();

    [BobcatSpec]
    public async Task no_copy_is_kept_in_memory_between_messages()
    {
        await GivenReceived(new InstallGauge(theGauge));
        await GivenReceived(new RecordPressure(theGauge, 20.5));

        await WhenReceived(new RecordPressure(theGauge, 21.0));

        await ThenPressures(theGauge, "20.5, 21.0");
        ThenNotInMemory(typeof(Gauge), theGauge);
    }

    [BobcatSpec]
    public async Task a_member_that_is_not_saved_is_lost_by_the_very_next_message()
    {
        await GivenReceived(new InstallGauge(theGauge));
        await GivenReceived(new RecordPressure(theGauge, 20.5));

        await WhenReceived(new NoteLastSeen(theGauge));

        await ThenNotedLastSeen(theGauge, Gauge.Nothing);
    }
}

[BobcatFeature("Reloading an event-sourced actor for every message")]
[BobcatRule("With the reload switch on, an event-sourced actor is rebuilt from its stream for every message")]
public class reloading_an_event_sourced_actor_for_every_message(FlightReloadSpecHost app)
    : FlightSpec(app), IClassFixture<FlightReloadSpecHost>
{
    private readonly Guid theFlight = Guid.NewGuid();

    [BobcatSpec]
    public async Task each_message_rebuilds_the_flight_from_its_stream()
    {
        await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));
        await GivenReceived(new BoardPassenger(theFlight, "Ann"));

        await WhenReceived(new BoardPassenger(theFlight, "Cy"));

        ThenEvents(new PassengerBoarded(2, "Cy"));
        await ThenFlightIs(theFlight, "Oslo", "Ann, Cy");
        ThenNotInMemory(typeof(Flight), theFlight);
    }

    // GH-7097. AnnounceGate's handler sets the gate itself, and the Apply method of its event does nothing. The inline
    // snapshot was written with the gate in it, so only a rebuild from the events alone loses it
    [BobcatSpec]
    public async Task a_member_changed_without_an_event_is_lost_by_the_very_next_message()
    {
        await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));
        await GivenReceived(new AnnounceGate(theFlight, "B12"));

        await WhenReceived(new PrintBoardingPass(theFlight, "Ann"));

        ThenEvents(new BoardingPassPrinted("Ann", "no gate"));
    }
}

// GH-7060. The round-trip check of an event-sourced actor: the copy held in memory against the actor rebuilt from its
// stream's events alone. The inline snapshot is written from the copy in memory, so reading it back would hide a member a
// handler changed without an event; the rebuild does not
[BobcatFeature("Checking that an event-sourced actor survives a rebuild from its stream")]
[BobcatRule("The round-trip check rebuilds an event-sourced actor from its stream and compares it with the copy in memory")]
public class checking_that_an_event_sourced_actor_survives_a_rebuild(FlightSpecHost app)
    : FlightSpec(app), IClassFixture<FlightSpecHost>
{
    private readonly Guid theFlight = Guid.NewGuid();
    private ActorRoundTrip? _roundTrip;

    [BobcatSpec]
    public async Task an_actor_whose_whole_state_comes_from_its_events_passes_the_check()
    {
        await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));
        await GivenReceived(new BoardPassenger(theFlight, "Ann"));
        await GivenReceived(new BoardPassenger(theFlight, "Cy"));

        await WhenTheFlightIsCheckedForARebuild(theFlight);

        ThenTheCheckPasses();
    }

    [BobcatSpec]
    public async Task a_member_no_event_records_fails_the_check_with_a_readable_difference()
    {
        await GivenReceived(new ScheduleFlight(theFlight, "Oslo"));
        await GivenReceived(new BoardPassenger(theFlight, "Ann"));
        await GivenReceived(new AnnounceGate(theFlight, "B12"));

        await WhenTheFlightIsCheckedForARebuild(theFlight);

        ThenTheCheckFailsOn("Gate", "B12", "null");
    }

    [When("the test checks that the flight {id} survives a rebuild from its stream")]
    public async Task WhenTheFlightIsCheckedForARebuild(Guid id) =>
        _roundTrip = await App.Host.CheckActorRoundTripAsync<Flight>(id);

    [Then("the check passes")]
    public void ThenTheCheckPasses() => SpecAssert.Fact(_roundTrip?.Passed == true, $"the check passes: {_roundTrip}");

    [Then("the check fails on {member}, which is {inMemory} in memory and {rebuilt} after the rebuild")]
    public void ThenTheCheckFailsOn(string member, string inMemory, string rebuilt)
    {
        SpecAssert.Fact(_roundTrip?.Passed == false, $"the check fails: {_roundTrip}");
        var difference = _roundTrip?.Differences.SingleOrDefault();
        SpecAssert.Check("member", difference?.Member ?? "none", member);
        // A value is written as JSON, so a text value comes in quotes
        SpecAssert.Check("in memory", difference?.InMemory.Trim('"') ?? "none", inMemory);
        SpecAssert.Check("after the rebuild", difference?.Reloaded.Trim('"') ?? "none", rebuilt);

        var failure = Record.Exception(() => _roundTrip!.AssertPassed());
        SpecAssert.Fact(failure is ActorRoundTripException && failure.Message.Contains($"{member} is ") &&
                        failure.Message.Contains("after the rebuild from its stream"),
            "AssertPassed() throws, naming the member and the rebuild");
    }
}

[BobcatFeature("Reloading an actor for every message outside Development")]
[BobcatRule("The reload switch is meant for tests: outside the Development environment it logs a warning at startup")]
public class reloading_outside_development : IAsyncDisposable
{
    private readonly CapturedLog _log = new();
    private IHost? _host;

    public async ValueTask DisposeAsync()
    {
        if (_host == null) return;
        await _host.StopAsync();
        _host.Dispose();
    }

    [BobcatSpec]
    public async Task the_switch_in_production_logs_a_warning()
    {
        await WhenAHostWithTheReloadSwitchStartsIn("Production");

        ThenAWarningNaming("ReloadOnEveryMessage", "Production");
    }

    [BobcatSpec]
    public async Task the_switch_in_development_logs_nothing()
    {
        await WhenAHostWithTheReloadSwitchStartsIn("Development");

        ThenNoWarningNaming("ReloadOnEveryMessage");
    }

    [When("a host with the reload switch on starts in the {environment} environment")]
    public async Task WhenAHostWithTheReloadSwitchStartsIn(string environment)
    {
        _host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseEnvironment(environment)
            .ConfigureLogging(x => x.AddProvider(_log))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gauge));
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "actor_specs_reload_warning");
                opts.AddSagaType(typeof(Gauge));
                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("reload_warning", 2));
                    actors.ReloadOnEveryMessage = true;
                });
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    [Then("a warning naming {first} and {second} is logged")]
    public void ThenAWarningNaming(string first, string second) =>
        SpecAssert.Fact(_log.Has(LogLevel.Warning, first, second), $"a warning names {first} and {second}");

    [Then("no warning naming {name} is logged")]
    public void ThenNoWarningNaming(string name) =>
        SpecAssert.Fact(!_log.Has(LogLevel.Warning, name), $"no warning names {name}");
}

// GH-6949, parts 2 and 5. A check that an actor survives a save and a load, and a way for a unit test to read the
// reminders a handler asked for. The cluster helper and storage faults (parts 3 and 4) stay internal to these tests
[BobcatFeature("Checking that an actor survives a reload")]
[Collection<SharedHost<ActorSpecHost>>]
public abstract class checking_that_an_actor_survives_a_reload(ActorSpecHost app) : ActorSpec(app)
{
    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theGauge = Guid.NewGuid();
    private ActorRoundTrip? _roundTrip;

    [BobcatRule("Without the reload switch, a member that is not saved goes unnoticed while the actor stays in memory")]
    public class without_the_reload_switch(ActorSpecHost app) : checking_that_an_actor_survives_a_reload(app)
    {
        [BobcatSpec]
        public async Task without_the_switch_the_same_mistake_goes_unnoticed()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new RecordPressure(theGauge, 20.5));

            await WhenReceived(new NoteLastSeen(theGauge));

            await ThenNotedLastSeen(theGauge, "20.5");
        }
    }

    [BobcatRule("The round-trip check passes only when a saved and reloaded actor equals the one in memory")]
    public class the_round_trip_check(ActorSpecHost app) : checking_that_an_actor_survives_a_reload(app)
    {
        [BobcatSpec]
        public async Task an_actor_whose_whole_state_is_saved_passes_the_check()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));
            await GivenReceived(new DeviceReading(theDevice, 21.0));

            await WhenTheDeviceIsCheckedForARoundTrip(theDevice);

            ThenTheCheckPasses();
        }

        [BobcatSpec]
        public async Task a_lost_member_fails_the_check_with_a_readable_difference()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new RecordPressure(theGauge, 20.5));

            await WhenTheGaugeIsCheckedForARoundTrip(theGauge);

            ThenTheCheckFailsOn("LastSeen", "20.5", "null");
        }

        [BobcatSpec]
        public async Task a_member_the_check_is_told_to_ignore_is_not_compared()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new RecordPressure(theGauge, 20.5));

            await WhenTheGaugeIsCheckedIgnoring(theGauge, "LastSeen");

            ThenTheCheckPasses();
        }
    }

    [BobcatRule("A unit test of a handler can read the reminders the handler scheduled and cancelled")]
    public class reading_reminders_in_a_unit_test(ActorSpecHost app) : checking_that_an_actor_survives_a_reload(app)
    {
        [BobcatSpec]
        public void a_unit_test_reads_the_reminder_a_handler_scheduled()
        {
            var sensor = GivenASensorWithNoHost();

            WhenTheSensorIsToldToWarnItsOwnerAt(sensor, "12:15");

            ThenTheSensorAskedForAReminder(sensor, "warn", "12:15");
        }

        [BobcatSpec]
        public void a_unit_test_reads_the_reminder_a_handler_cancelled()
        {
            var subscription = GivenASubscriptionWithNoHost();

            WhenTheSubscriptionIsToldToStopBilling(subscription);

            ThenTheSubscriptionCancelled(subscription, "billing");
        }
    }

    // ---- steps -----------------------------------------------------------------------------

    [When("the test checks that the device {id} survives a reload")]
    public async Task WhenTheDeviceIsCheckedForARoundTrip(Guid id) =>
        _roundTrip = await App.Host.CheckActorRoundTripAsync<Device>(id);

    [When("the test checks that the gauge {id} survives a reload")]
    public async Task WhenTheGaugeIsCheckedForARoundTrip(Guid id) =>
        _roundTrip = await App.Host.CheckActorRoundTripAsync<Gauge>(id);

    [When("the test checks that the gauge {id} survives a reload, ignoring its {member}")]
    public async Task WhenTheGaugeIsCheckedIgnoring(Guid id, string member) =>
        _roundTrip = await App.Host.CheckActorRoundTripAsync<Gauge>(id, ignoring: [member]);

    [Then("the check passes")]
    public void ThenTheCheckPasses() => SpecAssert.Fact(_roundTrip?.Passed == true, $"the check passes: {_roundTrip}");

    [Then("the check fails on {member}, which is {inMemory} in memory and {reloaded} after the reload")]
    public void ThenTheCheckFailsOn(string member, string inMemory, string reloaded)
    {
        SpecAssert.Fact(_roundTrip?.Passed == false, "the check fails");
        var difference = _roundTrip?.Differences.SingleOrDefault();
        SpecAssert.Check("member", difference?.Member ?? "none", member);
        SpecAssert.Check("in memory", difference?.InMemory ?? "none", inMemory);
        SpecAssert.Check("after the reload", difference?.Reloaded ?? "none", reloaded);

        var failure = Record.Exception(() => _roundTrip!.AssertPassed());
        SpecAssert.Fact(failure is ActorRoundTripException && failure.Message.Contains($"{member} is {inMemory} in memory"),
            "AssertPassed() throws, naming the member");
    }

    [Given("a sensor, with no host running")]
    public Sensor GivenASensorWithNoHost() => new() { Id = Guid.NewGuid() };

    [When("the test calls the sensor's handler that warns its owner at {time}")]
    public void WhenTheSensorIsToldToWarnItsOwnerAt(Sensor sensor, string time) =>
        sensor.Handle(new WarnOwnerAt(sensor.Id, Elapsed.At(time)));

    [Then("the sensor asked for a {name} reminder, due at {time}")]
    public void ThenTheSensorAskedForAReminder(Sensor sensor, string name, string time)
    {
        var reminder = sensor.RequestedReminders().SingleOrDefault(x => x.Name == name);
        SpecAssert.Fact(reminder is { IsCancelled: false }, $"a {name} reminder was scheduled");
        SpecAssert.Check("due at", reminder?.DueAt, (DateTimeOffset?)Elapsed.At(time));
        SpecAssert.Fact(reminder?.Message is WarnOwner, "its message warns the owner");
    }

    [Given("a subscription, with no host running")]
    public Subscription GivenASubscriptionWithNoHost() => new() { Id = Guid.NewGuid() };

    [When("the test calls the subscription's handler that stops billing")]
    public void WhenTheSubscriptionIsToldToStopBilling(Subscription subscription) =>
        subscription.Handle(new StopBilling(subscription.Id));

    [Then("the subscription cancelled its {name} reminder, and scheduled none")]
    public void ThenTheSubscriptionCancelled(Subscription subscription, string name)
    {
        var reminders = subscription.RequestedReminders();
        SpecAssert.Fact(reminders.Any(x => x.Name == name && x.IsCancelled), $"the {name} reminder was cancelled");
        SpecAssert.Fact(reminders.All(x => x.IsCancelled), "no reminder was scheduled");
    }
}
