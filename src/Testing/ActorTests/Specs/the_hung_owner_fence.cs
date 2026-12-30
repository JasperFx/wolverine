using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Bobcat;
using Wolverine.Transports;

namespace ActorTests.Specs;

/// <summary>The application of <see cref="ActorSpecHost" />, with the database queue fence turned on</summary>
public class FencedSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_fenced";

    protected override void Configure(WolverineOptions opts) =>
        opts.Durability.FenceExclusiveDatabaseQueueListeners = true;
}

// The slots of these applications are PostgreSQL queues. The fence is a lock the database holds for a slot's owner,
// so a node that is hung, or cut off from the rest, cannot go on reading a slot that was given to another node.
// These applications run in Solo mode, where the fence is off unless turned on. GH-7056: in Balanced mode it is on by
// default, see "The database queue fence of a Balanced actor cluster"
[BobcatFeature("The hung-owner fence of a database queue slot")]
[BobcatRule("A Solo node shares its slots with no one, and holds no database lock for them unless the fence is turned on")]
[Collection<SharedHost<ActorSpecHost>>]
public class the_hung_owner_fence_is_off_for_a_solo_node(ActorSpecHost app) : ActorSpec(app)
{
    [BobcatSpec]
    public async Task a_solo_slots_owner_holds_no_database_lock()
    {
        await ThenSlotsOwnedWithFence(2, ListenerFenceStatus.NotFenced);
    }
}

[BobcatFeature("The hung-owner fence of a database queue slot")]
[Collection<HostOf<the_hung_owner_fence, FencedSpecHost>>]
public abstract class the_hung_owner_fence : ActorSpec, IAsyncDisposable
{
    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theGauge = Guid.NewGuid();
    private readonly Guid theOtherGauge;

    protected the_hung_owner_fence(FencedSpecHost app) : base(app)
    {
        theOtherGauge = IdInTheSameSlotAs(typeof(Gauge), theGauge);
    }

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("With FenceExclusiveDatabaseQueueListeners on, the owner of a slot holds the slot's database lock")]
    public class holding_the_lock(FencedSpecHost app) : the_hung_owner_fence(app)
    {
        [BobcatSpec]
        public async Task with_the_fence_on_a_slots_owner_holds_its_database_lock()
        {
            await ThenSlotsOwnedWithFence(2, ListenerFenceStatus.Held);
        }
    }

    [BobcatRule("An actor handles its messages with the fence on")]
    public class handling_messages(FencedSpecHost app) : the_hung_owner_fence(app)
    {
        [BobcatSpec]
        public async Task actors_handle_their_messages_with_the_fence_on()
        {
            await GivenReceived(new RegisterDevice(theDevice));

            await WhenReceived(new DeviceReading(theDevice, 20.5));

            await ThenDeviceReadings(theDevice, "20.5");
            await ThenSlotsOwnedWithFence(2, ListenerFenceStatus.Held);
        }
    }

    [BobcatRule("A slot that loses its database lock stops at once, without waiting to be told")]
    public class losing_the_lock(FencedSpecHost app) : the_hung_owner_fence(app)
    {
        // GH-6945. A lost lock means another session may hold it, and with it the slot: this node is no longer the owner as
        // far as the database is concerned, whatever the leader last said. So the slot hands nothing more from its
        // mailboxes to a handler and keeps no actor in memory until it holds the lock again. A message already running
        // finishes, and its copy of the actor is not kept
        [BobcatSpec]
        public async Task a_slot_whose_lock_is_lost_holds_its_mailboxes_and_forgets_its_actors()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new InstallGauge(theOtherGauge));
            await GivenReceived(new RecordPressure(theOtherGauge, 5.0));
            GivenGaugesInTheSameSlot(theGauge, theOtherGauge);
            await GivenInTheMiddleOfASlowRecording(theGauge, 7.0);
            await GivenWaitingInTheMailbox(new RecordPressure(theGauge, 8.0));

            await WhenTheSlotsLockIsTakenAway(theGauge);

            await ThenSlotFenceIs(theGauge, ListenerFenceStatus.Lost);
            await ThenSoonNotInMemory(theOtherGauge);

            await WhenTheValveOpensAndTimePasses(theGauge, "2 seconds");

            await ThenPressures(theGauge, "7.0");
            ThenNotInMemory(typeof(Gauge), theGauge);

            await WhenTheLockIsLetGo();

            await ThenSlotFenceIs(theGauge, ListenerFenceStatus.Held);
            await ThenGoesOnToStorePressures(theGauge, "7.0, 8.0");
        }
    }

    [BobcatRule("A slot that loses its database lock while it takes waiting messages from its inbox hands them back, and does not run them")]
    public class losing_the_lock_during_a_recovery(FencedSpecHost app) : the_hung_owner_fence(app)
    {
        // GH-7124. A pass over the slot's inbox reads the waiting messages, claims them in the database and then hands them to
        // their actors. The lock can go in between. The new owner of the slot is the one to run them then, so this node
        // must neither run them nor keep them claimed
        [BobcatSpec]
        public async Task a_message_claimed_as_the_lock_was_lost_goes_back_for_the_new_owner()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenClaimsAreHeldUp();
            await GivenWaitingInTheSlotsInbox(new RecordPressure(theGauge, 9.0));
            await GivenTheSlotIsClaimingIt();

            await WhenTheSlotsLockIsTakenAway(theGauge);
            await WhenTheClaimGoesThrough();

            await ThenAnyNodeCanTakeTheMessage();
            await ThenNoPressures(theGauge);

            await WhenTheLockIsLetGo();

            await ThenStoresPressuresAfterTheNextPass(theGauge, "9.0");
        }
    }

    [BobcatRule("A slot that comes back to a node loads no actor before its listener holds the database lock")]
    public class coming_back_to_a_node(FencedSpecHost app) : the_hung_owner_fence(app)
    {
        // A node that gets a slot back owns it a moment before the slot's listener is built, and so before it can hold the
        // lock. The slot read the missing listener as "not fenced" and loaded its actors, next to the ones the last owner
        // may still have in memory (seen in CI, in "A hung owner of an actor slot")
        [BobcatSpec]
        public async Task a_slot_that_comes_back_loads_no_actor_before_it_holds_its_lock()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenTheSlotGivenUp(theGauge);

            await WhenTheSlotIsGivenBackBeforeItsListenerIsBuilt(theGauge);

            ThenTheSlotHasLoadedNothing(theGauge);

            await WhenTheSlotsListenerIsBuilt(theGauge);

            await ThenSlotFenceIs(theGauge, ListenerFenceStatus.Held);
            await ThenSoonInMemory(theGauge);
        }
    }
}
