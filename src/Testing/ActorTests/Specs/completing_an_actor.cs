using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("Completing an actor")]
[Collection<SharedHost<ActorSpecHost>>]
public abstract class completing_an_actor(ActorSpecHost app) : ActorSpec(app)
{
    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theParcel = Guid.NewGuid();

    [BobcatRule("MarkCompleted() ends the actor: its state, its registry row and its reminders are deleted")]
    public class mark_completed(ActorSpecHost app) : completing_an_actor(app)
    {
        [BobcatSpec]
        public async Task completing_an_actor_deletes_its_state_its_registry_row_and_its_reminders()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));

            await WhenReceived(new DecommissionDevice(theDevice));

            await ThenNoSaga<Device>(theDevice);
            await ThenNotRegistered(typeof(Device), theDevice);
            await ThenNoReminders(typeof(Device), theDevice);
            ThenNotInMemory(typeof(Device), theDevice);
        }
    }

    [BobcatRule("A completed actor no longer exists: a later message for it is a message for an actor that doesn't exist")]
    public class a_message_after_completing(ActorSpecHost app) : completing_an_actor(app)
    {
        [BobcatSpec]
        public async Task a_message_for_a_completed_actor_finds_no_actor()
        {
            await GivenReceived(new ShipParcel(theParcel, "Austin"));
            await GivenReceived(new DeliverParcel(theParcel));

            await WhenReceived(new ScanParcel(theParcel, "Memphis"));

            await ThenTrailShowsUnknownParcel(theParcel, "Memphis");
            await ThenNoSaga<Parcel>(theParcel);
            await ThenNotRegistered(typeof(Parcel), theParcel);
        }
    }

    [BobcatRule("IActorRegistry.StopAsync() completes an actor from outside, as MarkCompleted() would, and answers Accepted")]
    public class stopping_from_outside(ActorSpecHost app) : completing_an_actor(app)
    {
        [BobcatSpec]
        public async Task stopping_an_actor_completes_it()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));

            await WhenStopped(typeof(Device), theDevice);

            ThenAnswered(ActorControlOutcome.Accepted);
            await ThenNoDeviceState(theDevice);
            await ThenNotRegistered(typeof(Device), theDevice);
            await ThenNoReminders(typeof(Device), theDevice);
            ThenNotInMemory(typeof(Device), theDevice);
        }
    }

    [BobcatRule("StopAsync() puts a stop message in the actor's own mailbox, so the actor handles the messages already there before it stops")]
    public class a_stop_waits_its_turn(ActorSpecHost app) : completing_an_actor(app)
    {
        [BobcatSpec]
        public async Task a_stop_runs_after_the_messages_already_in_the_mailbox()
        {
            await GivenReceived(new ShipParcel(theParcel, "Austin"));

            await WhenTracked("scans at Memphis, Dallas and Austin are sent to the parcel, and an operator stops it right behind them",
                async bus =>
                {
                    await bus.SendAsync(new ScanParcel(theParcel, "Memphis"));
                    await bus.SendAsync(new ScanParcel(theParcel, "Dallas"));
                    await bus.SendAsync(new ScanParcel(theParcel, "Austin"));
                    await theRegistry.StopAsync(UriOf(typeof(Parcel), theParcel));
                });

            await ThenTrailShows(theParcel, "Memphis", "Dallas", "Austin");
            await ThenNoSaga<Parcel>(theParcel);
            await ThenNotRegistered(typeof(Parcel), theParcel);
        }
    }

    [BobcatRule("A control answers NotFound for an actor that isn't registered")]
    public class stopping_an_actor_that_is_not_there(ActorSpecHost app) : completing_an_actor(app)
    {
        [BobcatSpec]
        public async Task stopping_an_actor_that_is_not_registered_answers_not_found()
        {
            await WhenStopped(typeof(Device), theDevice);

            ThenAnswered(ActorControlOutcome.NotFound);
        }
    }

    [BobcatRule("A control answers UnknownActorType for an identity that names no actor type of the application")]
    public class stopping_an_unknown_actor_type(ActorSpecHost app) : completing_an_actor(app)
    {
        [BobcatSpec]
        public async Task stopping_an_identity_that_names_no_actor_type_answers_unknown_actor_type()
        {
            await WhenStoppedByIdentity("actor://nothing/1");

            ThenAnswered(ActorControlOutcome.UnknownActorType);
        }
    }
}
