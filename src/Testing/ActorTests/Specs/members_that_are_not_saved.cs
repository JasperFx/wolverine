using Bobcat;
using Bobcat.Xunit;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// A Gauge keeps the pressure it last saw in a member that is not serialized with its state. NoteLastSeen has the
// gauge write that member down in its saved state, which is how a specification sees it
[BobcatFeature("Members that are not saved with an actor's state")]
[Collection<HostOf<members_that_are_not_saved, ActorSpecHost>>]
public abstract class members_that_are_not_saved(ActorSpecHost app) : ActorSpec(app), IAsyncDisposable
{
    private readonly Guid theGauge = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("A member that is not saved keeps its value for as long as the actor stays in memory")]
    public class while_in_memory(ActorSpecHost app) : members_that_are_not_saved(app)
    {
        [BobcatSpec]
        public async Task an_unsaved_member_is_kept_while_the_actor_stays_in_memory()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new RecordPressure(theGauge, 20.5));

            await WhenReceived(new NoteLastSeen(theGauge));

            await ThenNotedLastSeen(theGauge, "20.5");
        }
    }

    [BobcatRule("A member that is not saved is lost when a failed message throws the copy in memory away")]
    public class after_a_failed_message(ActorSpecHost app) : members_that_are_not_saved(app)
    {
        [BobcatSpec]
        public async Task an_unsaved_member_is_lost_after_a_failed_message()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new RecordPressure(theGauge, 20.5));

            // Fails once; the retry is what writes down the pressure the gauge last saw
            await WhenReceived(new JamGauge(theGauge));

            ThenRetried();
            await ThenNotedLastSeen(theGauge, Gauge.Nothing);
        }
    }

    [BobcatRule("A member that is not saved is lost when the actor is dropped from memory")]
    public class after_passivation(ActorSpecHost app) : members_that_are_not_saved(app)
    {
        [BobcatSpec]
        public async Task an_unsaved_member_is_lost_on_passivation()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new RecordPressure(theGauge, 20.5));
            await GivenPassivated(typeof(Gauge), theGauge);

            await WhenReceived(new NoteLastSeen(theGauge));

            await ThenNotedLastSeen(theGauge, Gauge.Nothing);
        }
    }

    [BobcatRule("A member that is not saved is lost when the actor's slot changes owner")]
    public class after_a_change_of_owner(ActorSpecHost app) : members_that_are_not_saved(app)
    {
        [BobcatSpec]
        public async Task an_unsaved_member_is_lost_when_the_slot_changes_owner()
        {
            await GivenReceived(new InstallGauge(theGauge));
            await GivenReceived(new RecordPressure(theGauge, 20.5));
            await GivenSlotGivenUp(typeof(Gauge), theGauge);
            await GivenSlotHasItsNextOwner(typeof(Gauge), theGauge);

            await WhenReceived(new NoteLastSeen(theGauge));

            await ThenNotedLastSeen(theGauge, Gauge.Nothing);
        }
    }
}
