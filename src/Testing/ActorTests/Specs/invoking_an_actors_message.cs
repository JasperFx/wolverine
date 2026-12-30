using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// InvokeAsync() of an actor's message: the caller runs the message itself and waits for it, where a message that is
// sent goes to the actor's mailbox. A Gauge keeps the pressure it last saw in a member that is not saved, so what an
// invoked NoteLastSeen writes down shows which copy of the gauge it ran against
[BobcatFeature("Invoking a message for an actor")]
[Collection<SharedHost<ActorSpecHost>>]
public abstract class invoking_an_actors_message : ActorSpec, IAsyncDisposable
{
    private readonly Guid theGauge = Guid.NewGuid();
    private readonly Guid theOtherGauge;

    protected invoking_an_actors_message(ActorSpecHost app) : base(app)
    {
        theOtherGauge = IdInTheSameSlotAs(typeof(Gauge), theGauge);
    }

    // A recording still held at the valve finishes once its specification is over
    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("InvokeAsync() runs an actor's message against a copy of the actor it loads from storage, not the copy the actor's slot holds in memory")]
    public class a_copy_of_its_own(ActorSpecHost app) : invoking_an_actors_message(app)
    {
        [BobcatSpec]
        public async Task an_invoked_message_runs_against_its_own_copy_from_storage()
        {
            await GivenReceived(new InstallGauge(theGauge));

            // The copy in memory last saw 20.5; the stored state never holds what the gauge last saw
            await GivenReceived(new RecordPressure(theGauge, 20.5));

            await WhenInvoked(new NoteLastSeen(theGauge));

            ThenInvokeSucceeded();
            await ThenNotedLastSeen(theGauge, Gauge.Nothing);
        }
    }

    [BobcatRule("What an invoked message changes is saved with the actor's state")]
    public class what_is_saved(ActorSpecHost app) : invoking_an_actors_message(app)
    {
        [BobcatSpec]
        public async Task what_an_invoked_message_changes_is_saved()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new RecordPressure(theGauge, 20.5));

            await WhenInvoked(new RecordPressure(theGauge, 21.0));

            ThenInvokeSucceeded();
            await ThenPressures(theGauge, "20.5, 21.0");
        }
    }

    [BobcatRule("An invoked message never waits in a mailbox: it runs at once, even while the actor is handling a message from its mailbox")]
    public class past_the_mailbox(ActorSpecHost app) : invoking_an_actors_message(app)
    {
        [BobcatSpec]
        public async Task an_invoke_does_not_wait_behind_the_actors_mailbox()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenInTheMiddleOfASlowRecording(theGauge, 20.5);

            await WhenInvoked(new RecordPressure(theGauge, 21.0));

            ThenInvokeSucceeded();
            await ThenPressures(theGauge, "21.0");
            ThenStillInTheMiddle(theGauge);
        }
    }

    [BobcatRule("An actor's handler can invoke a message for another actor in its own slot, and does not wait for that actor's mailbox")]
    public class invoking_from_another_actor(ActorSpecHost app) : invoking_an_actors_message(app)
    {
        [BobcatSpec]
        public async Task an_actor_invokes_another_actor_in_its_own_slot()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new InstallGauge(theOtherGauge));
            GivenGaugesInTheSameSlot(theGauge, theOtherGauge);

            await WhenReceived(new RelayPressure(theGauge, theOtherGauge, 21.0));

            await ThenPressures(theOtherGauge, "21.0");
            await ThenRelays(theGauge, 1);
        }
    }

    [BobcatRule("Two actors that invoke each other do not deadlock: the first actor's message fails the version check, is tried once more, and is dead-lettered")]
    public class actors_that_invoke_each_other(ActorSpecHost app) : invoking_an_actors_message(app)
    {
        // A ping to one gauge invokes a pong for the other, whose handler invokes an echo for the first. The echo saves
        // the first gauge underneath its own ping, so the ping can never be saved
        [BobcatSpec]
        public async Task two_actors_that_invoke_each_other_do_not_deadlock()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new InstallGauge(theOtherGauge));

            await WhenReceived(new Ping(theGauge, theOtherGauge));

            ThenAttempted<Ping>(2);
            ThenDeadLettered<Ping, SagaConcurrencyException>();

            // Each attempt's pong and echo were saved by their own invokes; the ping never was
            await ThenPingsPongsAndEchoes(theGauge, 0, 0, 2);
            await ThenPingsPongsAndEchoes(theOtherGauge, 0, 2, 0);
        }
    }

    [BobcatRule("Two overlapping invokes for one actor both succeed: the one that loses the version check runs again against a fresh load")]
    public class overlapping_invokes(ActorSpecHost app) : invoking_an_actors_message(app)
    {
        [BobcatSpec]
        public async Task two_overlapping_invokes_both_succeed()
        {
            await GivenReceived(new InstallGauge(theGauge));

            await WhenTwoInvokesOverlap(21.0, 21.5, theGauge);

            ThenBothInvokesSucceeded();
            ThenSlowRecordingRan(theGauge, 3);
            await ThenPressuresInEitherOrder(theGauge, "21.0, 21.5");
        }
    }
}

// The application of the long-running step specifications has an execution timeout of one second
[BobcatFeature("An invoked message for an actor, and timeouts")]
[Collection<HostOf<invoking_an_actors_message_and_timeouts, LongRunningSpecHost>>]
public abstract class invoking_an_actors_message_and_timeouts(LongRunningSpecHost app) : ActorSpec(app)
{
    private readonly Guid theGauge = Guid.NewGuid();

    [BobcatRule("The application's execution timeout does not apply to an invoked message for an actor")]
    public class the_execution_timeout(LongRunningSpecHost app) : invoking_an_actors_message_and_timeouts(app)
    {
        [BobcatSpec]
        public async Task an_invoke_outlasts_the_execution_timeout()
        {
            await GivenReceived(new InstallGauge(theGauge));

            await WhenInvoked(new RecordPressureAfter(theGauge, 21.0, 2000));

            ThenInvokeSucceeded();
            ThenInvokeTookAtLeast("2 seconds");
            await ThenPressures(theGauge, "21.0");
        }
    }

    [BobcatRule("The timeout given to InvokeAsync() is ignored for an actor's message")]
    public class the_timeout_of_the_call(LongRunningSpecHost app) : invoking_an_actors_message_and_timeouts(app)
    {
        [BobcatSpec]
        public async Task an_invoke_outlasts_the_timeout_it_was_given()
        {
            await GivenReceived(new InstallGauge(theGauge));

            await WhenInvokedWithTimeout(new RecordPressureAfter(theGauge, 21.0, 2000), "1 second");

            ThenInvokeSucceeded();
            ThenInvokeTookAtLeast("2 seconds");
            await ThenPressures(theGauge, "21.0");
        }
    }
}
