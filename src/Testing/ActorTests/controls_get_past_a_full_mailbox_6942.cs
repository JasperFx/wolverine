using ActorTests.Backends;
using ActorTests.Specs;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Util;

namespace ActorTests;

// GH-6942 (decided 12/29). Wolverine's own controls (IActorRegistry's stop, passivate and reminder controls) always get
// past a full mailbox, whatever the overflow policy, and whether or not the control lane is on. These run with the
// control lane off, which is the default, where a control waits its turn in the mailbox: it is never dead-lettered,
// discarded or the cause of a parking, and it takes no room from the application's messages

/// <summary>Pumps whose mailboxes hold at most three messages, with the control lane off</summary>
public abstract class MailboxLimitHost : IAsyncLifetime
{
    public const int Limit = 3;

    private static readonly PostgresqlActors Backend = new();

    protected abstract ActorMailboxOverflow Overflow { get; }

    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        var schema = Backend.SchemaFor($"actors_6942_{Overflow.ToString().ToLowerInvariant()}");

        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Pump>();

                Backend.PersistMessages(opts, schema);
                opts.AddSagaType<Pump>();

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, schema, "pumps", 2));
                    actors.ForActor<Pump>(x => x.MailboxLimit(Limit, Overflow));
                });
            }).StartAsync();

        await Host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }
}

public class DeadLetteringMailboxHost : MailboxLimitHost
{
    protected override ActorMailboxOverflow Overflow => ActorMailboxOverflow.DeadLetter;
}

public class DiscardingMailboxHost : MailboxLimitHost
{
    protected override ActorMailboxOverflow Overflow => ActorMailboxOverflow.Discard;
}

public class ParkingMailboxHost : MailboxLimitHost
{
    protected override ActorMailboxOverflow Overflow => ActorMailboxOverflow.Park;
}

public abstract class controls_get_past_a_full_mailbox_6942<THost>(THost app) : IClassFixture<THost>, IAsyncDisposable
    where THost : MailboxLimitHost
{
    private readonly IHost _host = app.Host;
    private readonly List<Guid> _valvesShut = [];

    // No test leaves a pump waiting at its valve
    public ValueTask DisposeAsync()
    {
        foreach (var pump in _valvesShut) Valve.Open(pump);
        return ValueTask.CompletedTask;
    }

    protected static CancellationToken ct => TestContext.Current.CancellationToken;

    protected WolverineRuntime theRuntime => _host.GetRuntime();

    protected IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    protected static Uri uriOf(Guid pump) => new($"actor://pump/{pump}");

    private protected ActorActivation? activationOf(Guid pump)
    {
        var identity = uriOf(pump).ToString();
        var actors = theRuntime.ActorRuntime()!;
        actors.TryResolve(identity, out var type, out _, out var tenant).ShouldBeTrue();
        return actors.SlotFor(type, identity, tenant).TryFind(identity, out var activation) ? activation : null;
    }

    protected int waitingFor(Guid pump) => activationOf(pump)?.QueueCount ?? 0;

    protected async Task<int> deadLetteredAsync(params Type[] messageTypes)
    {
        var count = 0;
        foreach (var messageType in messageTypes)
        {
            var results = await theRuntime.Storage.DeadLetters.QueryAsync(
                new DeadLetterEnvelopeQuery { MessageType = messageType.ToMessageTypeName() }, CancellationToken.None);
            count += results.TotalCount;
        }

        return count;
    }

    private Task<int> deadLetteredControlsAsync() =>
        deadLetteredAsync(typeof(StopActor), typeof(PassivateActor), typeof(ControlActorReminder));

    // A pump in the middle of a slow reading of 20, with this many more readings waiting behind it
    protected async Task<Guid> aBusyPumpWithReadingsWaitingAsync(int waiting)
    {
        var pump = Guid.NewGuid();

        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new InstallPump(pump));

        Valve.Shut(pump);
        _valvesShut.Add(pump);

        var bus = _host.MessageBus();
        await bus.SendAsync(new PumpReadingSlowly(pump, 20));
        await Poll.UntilAsync(() => Valve.WaitingAt(pump) == 1, 30.Seconds());

        for (var i = 0; i < waiting; i++)
        {
            await bus.SendAsync(new PumpReading(pump, 20.5 + i * 0.5));
        }

        await Poll.UntilAsync(() => waitingFor(pump) == waiting, 30.Seconds());
        return pump;
    }

    // The control is taken in behind the readings of a full mailbox: not dead-lettered, not discarded, and the pump is
    // not parked for it
    protected async Task theControlIsAcceptedAsync(Guid pump, Func<Uri, Task<ActorControlResult>> control)
    {
        theRuntime.ActorRuntime()!.Options.ControlLane.ShouldBeFalse();
        waitingFor(pump).ShouldBe(MailboxLimitHost.Limit);
        var deadLetteredBefore = await deadLetteredControlsAsync();

        (await control(uriOf(pump))).Outcome.ShouldBe(ActorControlOutcome.Accepted);

        await Poll.UntilAsync(() => waitingFor(pump) == MailboxLimitHost.Limit + 1, 10.Seconds());

        activationOf(pump)!.IsParked.ShouldBeFalse();
        (await deadLetteredControlsAsync()).ShouldBe(deadLetteredBefore);
    }

    protected async Task<double[]> readingsOfAsync(Guid pump) =>
        (await theRegistry.StateAsync<Pump>(pump, token: ct))?.Readings.ToArray() ?? [];

    protected async Task theReadingsAreHandledAsync(Guid pump, params double[] readings)
    {
        Valve.Open(pump);
        await Poll.UntilAsync(async () => (await readingsOfAsync(pump)).SequenceEqual(readings), 30.Seconds());
    }

    [Fact]
    public async Task a_stop_gets_past_a_full_mailbox()
    {
        var pump = await aBusyPumpWithReadingsWaitingAsync(MailboxLimitHost.Limit);

        await theControlIsAcceptedAsync(pump, actor => theRegistry.StopAsync(actor, ct));

        // The readings ahead of it are handled first, and then the stop completes the pump
        Valve.Open(pump);
        await Poll.UntilAsync(async () => await theRegistry.FindAsync(uriOf(pump), ct) == null, 30.Seconds());
    }

    [Fact]
    public async Task a_passivation_gets_past_a_full_mailbox()
    {
        var pump = await aBusyPumpWithReadingsWaitingAsync(MailboxLimitHost.Limit);

        await theControlIsAcceptedAsync(pump, actor => theRegistry.PassivateAsync(actor, ct));

        await theReadingsAreHandledAsync(pump, 20, 20.5, 21, 21.5);
        await Poll.UntilAsync(
            async () => (await theRegistry.FindAsync(uriOf(pump), ct))?.Record.Status == ActorStatus.Passivated, 30.Seconds());
    }

    [Fact]
    public async Task cancelling_a_reminder_gets_past_a_full_mailbox()
    {
        var pump = await aBusyPumpWithReadingsWaitingAsync(MailboxLimitHost.Limit);

        await theControlIsAcceptedAsync(pump, actor => theRegistry.CancelReminderAsync(actor, "self-test", ct));

        await theReadingsAreHandledAsync(pump, 20, 20.5, 21, 21.5);
        await Poll.UntilAsync(
            async () => (await theRegistry.RemindersAsync(uriOf(pump), ct)).All(x => x.Name != "self-test"), 30.Seconds());
    }

    [Fact]
    public async Task rescheduling_a_reminder_gets_past_a_full_mailbox()
    {
        var pump = await aBusyPumpWithReadingsWaitingAsync(MailboxLimitHost.Limit);
        var nextDue = DateTimeOffset.UtcNow.AddHours(6);

        await theControlIsAcceptedAsync(pump, actor => theRegistry.RescheduleReminderAsync(actor, "self-test", nextDue, ct));

        await theReadingsAreHandledAsync(pump, 20, 20.5, 21, 21.5);
        await Poll.UntilAsync(async () =>
        {
            var reminder = (await theRegistry.RemindersAsync(uriOf(pump), ct)).SingleOrDefault(x => x.Name == "self-test");
            return reminder != null && (reminder.NextDue - nextDue).Duration() < 1.Seconds();
        }, 30.Seconds());
    }

    [Fact]
    public async Task firing_a_reminder_now_gets_past_a_full_mailbox()
    {
        var pump = await aBusyPumpWithReadingsWaitingAsync(MailboxLimitHost.Limit);

        await theControlIsAcceptedAsync(pump, actor => theRegistry.FireReminderNowAsync(actor, "self-test", ct));

        // Once the readings are handled the reminder comes due at its slot's next poll, and the pump tests itself
        await theReadingsAreHandledAsync(pump, 20, 20.5, 21, 21.5);
        await Poll.UntilAsync(async () => (await theRegistry.StateAsync<Pump>(pump, token: ct))?.SelfTests >= 1, 30.Seconds());
    }

    [Fact]
    public async Task a_control_that_waits_in_the_mailbox_takes_no_room_from_the_messages()
    {
        // One short of full
        var pump = await aBusyPumpWithReadingsWaitingAsync(MailboxLimitHost.Limit - 1);
        var deadLetteredBefore = await deadLetteredAsync(typeof(PumpReading), typeof(PassivateActor));

        (await theRegistry.PassivateAsync(uriOf(pump), ct)).Outcome.ShouldBe(ActorControlOutcome.Accepted);
        await Poll.UntilAsync(() => waitingFor(pump) == MailboxLimitHost.Limit, 10.Seconds());

        // Three things wait, and one of them is a control: there is still room for a third reading
        await _host.MessageBus().SendAsync(new PumpReading(pump, 21.5));
        await Poll.UntilAsync(() => waitingFor(pump) == MailboxLimitHost.Limit + 1, 10.Seconds());

        activationOf(pump)!.IsParked.ShouldBeFalse();
        (await deadLetteredAsync(typeof(PumpReading), typeof(PassivateActor))).ShouldBe(deadLetteredBefore);

        // In the order they arrived: the passivation between the second reading and the third, which loads the pump again
        await theReadingsAreHandledAsync(pump, 20, 20.5, 21, 21.5);
    }

    // A full mailbox with a passivation behind its readings. What the limit does with the next reading is what it did
    // before: the derived classes say what, policy by policy
    protected async Task<Guid> aFullMailboxWithAControlBehindItsReadingsAsync()
    {
        var pump = await aBusyPumpWithReadingsWaitingAsync(MailboxLimitHost.Limit);
        await theControlIsAcceptedAsync(pump, actor => theRegistry.PassivateAsync(actor, ct));
        return pump;
    }

    // Over once the reading is settled, which a reading turned away at a full mailbox is at once
    protected Task oneMoreReadingIsSentAndSettledAsync(Guid pump, double value) =>
        _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds()).DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new PumpReading(pump, value));

    protected ValueTask oneMoreReadingIsSentAsync(Guid pump, double value) =>
        _host.MessageBus().SendAsync(new PumpReading(pump, value));
}

public class controls_get_past_a_full_mailbox_that_dead_letters_6942(DeadLetteringMailboxHost app)
    : controls_get_past_a_full_mailbox_6942<DeadLetteringMailboxHost>(app)
{
    [Fact]
    public async Task a_reading_that_arrives_behind_the_control_is_still_dead_lettered()
    {
        var before = await deadLetteredAsync(typeof(PumpReading));
        var pump = await aFullMailboxWithAControlBehindItsReadingsAsync();

        await oneMoreReadingIsSentAndSettledAsync(pump, 22);

        (await deadLetteredAsync(typeof(PumpReading))).ShouldBe(before + 1);
        waitingFor(pump).ShouldBe(MailboxLimitHost.Limit + 1);
        await theReadingsAreHandledAsync(pump, 20, 20.5, 21, 21.5);
    }
}

public class controls_get_past_a_full_mailbox_that_discards_6942(DiscardingMailboxHost app)
    : controls_get_past_a_full_mailbox_6942<DiscardingMailboxHost>(app)
{
    [Fact]
    public async Task a_reading_that_arrives_behind_the_control_is_still_discarded()
    {
        var before = await deadLetteredAsync(typeof(PumpReading));
        var pump = await aFullMailboxWithAControlBehindItsReadingsAsync();

        await oneMoreReadingIsSentAndSettledAsync(pump, 22);

        // Dropped: it neither waits nor is dead-lettered, and the pump never takes it
        waitingFor(pump).ShouldBe(MailboxLimitHost.Limit + 1);
        (await deadLetteredAsync(typeof(PumpReading))).ShouldBe(before);

        await theReadingsAreHandledAsync(pump, 20, 20.5, 21, 21.5);
        await Poll.UntilAsync(() => waitingFor(pump) == 0, 30.Seconds());
        (await readingsOfAsync(pump)).ShouldBe([20, 20.5, 21, 21.5]);
    }
}

public class controls_get_past_a_full_mailbox_that_parks_6942(ParkingMailboxHost app)
    : controls_get_past_a_full_mailbox_6942<ParkingMailboxHost>(app)
{
    [Fact]
    public async Task a_reading_that_arrives_behind_the_control_still_parks_the_pump()
    {
        var pump = await aFullMailboxWithAControlBehindItsReadingsAsync();

        await oneMoreReadingIsSentAsync(pump, 22);

        // The reading is kept, and the pump is parked for it
        await Poll.UntilAsync(() => activationOf(pump)?.IsParked == true, 30.Seconds());
        waitingFor(pump).ShouldBe(MailboxLimitHost.Limit + 2);

        // Resumed, it handles everything it held, in order
        Valve.Open(pump);
        await Poll.UntilAsync(async () =>
            (await theRegistry.ResumeAsync(uriOf(pump), ct)).Outcome == ActorControlOutcome.Accepted, 30.Seconds());
        await Poll.UntilAsync(async () => (await readingsOfAsync(pump)).SequenceEqual([20, 20.5, 21, 21.5, 22]),
            30.Seconds());
    }
}
