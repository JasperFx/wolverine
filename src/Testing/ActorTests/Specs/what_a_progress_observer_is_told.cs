using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// GH-7094. The application has two progress observers: a slow one, registered first and held up in the middle of its first
// report, and another one that is never held up
[BobcatFeature("Long-running work: what a progress observer is told")]
[Collection<HostOf<what_a_progress_observer_is_told, LongRunningSpecHost>>]
public abstract class what_a_progress_observer_is_told(LongRunningSpecHost app)
    : ActorSpec(app), IAsyncDisposable
{
    private readonly Guid theReindex = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("A progress observer is told what one step reported in the order the step made the reports, however long it takes over each")]
    public class the_order_of_the_reports(LongRunningSpecHost app) : what_a_progress_observer_is_told(app)
    {
        [BobcatSpec]
        public async Task the_end_of_a_step_does_not_overtake_its_earlier_reports()
        {
            await GivenReceived(new StartReindex(theReindex));
            GivenSlowObserverHeldUp(typeof(Reindex), theReindex);
            await GivenStepRunning(theReindex, pages: 2, page: 2);
            await GivenObserverTold(typeof(Reindex), theReindex, "page 2");
            await GivenStepRanToItsEnd(typeof(Reindex), theReindex);

            WhenSlowObserverCarriesOn(typeof(Reindex), theReindex);

            await ThenSlowObserverWasTold(typeof(Reindex), theReindex, "Started, page 2, Completed");
        }
    }

    [BobcatRule("An observer that falls behind is told the latest progress in place of the progress it missed, and always how the step started and ended")]
    public class an_observer_that_falls_behind(LongRunningSpecHost app) : what_a_progress_observer_is_told(app)
    {
        [BobcatSpec]
        public async Task an_observer_that_falls_behind_is_told_the_latest_progress()
        {
            await GivenReceived(new StartReindex(theReindex));
            GivenSlowObserverHeldUp(typeof(Reindex), theReindex);
            await GivenStepRunning(theReindex, pages: 2, page: 1);
            await GivenObserverTold(typeof(Reindex), theReindex, "page 1");
            GivenStepWentOnTo(theReindex, page: 2);
            await GivenObserverTold(typeof(Reindex), theReindex, "page 2");
            await GivenStepRanToItsEnd(typeof(Reindex), theReindex);

            WhenSlowObserverCarriesOn(typeof(Reindex), theReindex);

            await ThenSlowObserverWasTold(typeof(Reindex), theReindex, "Started, page 2, Completed");
        }
    }

    [BobcatRule("Neither the step nor another observer waits for a slow progress observer")]
    public class a_slow_observer(LongRunningSpecHost app) : what_a_progress_observer_is_told(app)
    {
        [BobcatSpec]
        public async Task a_step_completes_while_a_progress_observer_is_held_up()
        {
            await GivenReceived(new StartReindex(theReindex));
            GivenSlowObserverHeldUp(typeof(Reindex), theReindex);
            await GivenStepRunning(theReindex, pages: 2, page: 2);

            WhenStepRunsToItsEnd(theReindex);

            await ThenReindexStored(theReindex, pages: 2, finished: true);
            await ThenStepEndedAs(typeof(Reindex), theReindex, ActorProgressTransition.Completed);
            ThenSlowObserverIsStillHeldUp(typeof(Reindex), theReindex);
        }
    }
}
