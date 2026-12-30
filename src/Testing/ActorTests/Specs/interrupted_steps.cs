using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// One node stands in for two: stopping the slot's listener is what the old owner does when the slot moves, and
// starting it again is what the next owner does
[BobcatFeature("Long-running work: interrupted steps resume on the next owner")]
[Collection<HostOf<interrupted_steps, LongRunningSpecHost>>]
public abstract class interrupted_steps(LongRunningSpecHost app)
    : ActorSpec(app), IAsyncDisposable
{
    private readonly Guid theReindex = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("A step still running when its node gives the actor's slot up is reported as Interrupted, and nothing its message did is committed")]
    public class a_step_cut_short(LongRunningSpecHost app) : interrupted_steps(app)
    {
        [BobcatSpec]
        public async Task a_step_cut_short_by_its_slot_being_given_up_is_interrupted_and_commits_nothing()
        {
            await GivenReceived(new StartReindex(theReindex));
            await GivenStepRunning(theReindex, pages: 5, page: 2);

            await WhenSlotGivenUp(typeof(Reindex), theReindex);

            await ThenStepEndedAs(typeof(Reindex), theReindex, ActorProgressTransition.Interrupted);
            await ThenReindexStored(theReindex, pages: 0, finished: false);
        }
    }

    [BobcatRule("The slot's next owner runs an interrupted step again from the step's own checkpoints, and the interrupted run doesn't count as an attempt")]
    public class running_the_step_again(LongRunningSpecHost app) : interrupted_steps(app)
    {
        [BobcatSpec]
        public async Task an_interrupted_step_runs_again_on_the_slots_next_owner()
        {
            await GivenReceived(new StartReindex(theReindex));
            await GivenStepRunning(theReindex, pages: 5, page: 2);
            await GivenSlotGivenUp(typeof(Reindex), theReindex);

            await WhenSlotGetsItsNextOwner(typeof(Reindex), theReindex);

            await ThenStepRanAgainFromItsCheckpoint(theReindex, runs: 2, page: 2);
            ThenEveryRunWasAttempt(theReindex, attempt: 1);
            await ThenStepEndedAs(typeof(Reindex), theReindex, ActorProgressTransition.Completed);
            await ThenReindexStored(theReindex, pages: 5, finished: true);
            await ThenReindexSavedBy(theReindex, runs: 1);
        }
    }
}
