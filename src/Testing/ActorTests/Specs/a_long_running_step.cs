using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

[BobcatFeature("Long-running work: a long-running step")]
[Collection<HostOf<a_long_running_step, LongRunningSpecHost>>]
public abstract class a_long_running_step(LongRunningSpecHost app)
    : ActorSpec(app), IAsyncDisposable
{
    private readonly Guid theReindex = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("A step reports its progress while it runs, and the registry gives the latest progress")]
    public class progress_of_a_step(LongRunningSpecHost app) : a_long_running_step(app)
    {
        [BobcatSpec]
        public async Task progress_is_visible_while_the_step_runs()
        {
            await GivenReceived(new StartReindex(theReindex));

            await WhenStepRuns(theReindex, pages: 5, page: 2);

            await ThenProgressIs(typeof(Reindex), theReindex, processed: 2, total: 5, step: "page 2");
            ThenStepStillRunning(typeof(Reindex), theReindex);
        }
    }

    [BobcatRule("A step can count what it skipped, what failed without failing the whole step, and anything else under a name of its own")]
    public class what_a_step_can_count(LongRunningSpecHost app) : a_long_running_step(app)
    {
        [BobcatSpec]
        public async Task a_step_counts_what_it_skipped_what_failed_and_its_own_counters()
        {
            await GivenReceived(new StartReindex(theReindex));

            await WhenStepRunsOverBadPages(theReindex, pages: 4, emptyPage: 2, brokenPage: 3, page: 4);

            ThenProgressCountsSkippedAndFailed(typeof(Reindex), theReindex, skipped: 1, failed: 1);
            ThenProgressCounts(typeof(Reindex), theReindex, count: 200, counter: "documents");
        }
    }

    [BobcatRule("How long a step may go without reporting is carried on its progress")]
    public class the_time_between_reports(LongRunningSpecHost app) : a_long_running_step(app)
    {
        [BobcatSpec]
        public async Task the_progress_says_how_long_the_step_may_go_without_reporting()
        {
            await GivenReceived(new StartReindex(theReindex));

            await WhenStepRuns(theReindex, pages: 5, page: 1);

            ThenProgressExpectedWithin(typeof(Reindex), theReindex, "2 minutes");
        }
    }

    [BobcatRule("CancelStepAsync cancels the running step from outside the mailbox, and the step ends Cancelled")]
    public class cancelling_a_step(LongRunningSpecHost app) : a_long_running_step(app)
    {
        [BobcatSpec]
        public async Task a_running_step_is_cancelled_from_outside_the_mailbox()
        {
            await GivenReceived(new StartReindex(theReindex));
            await GivenStepRunning(theReindex, pages: 5, page: 2);

            await WhenStepCancelled(typeof(Reindex), theReindex);

            ThenCancellationIs(ActorControlOutcome.Accepted);
            await ThenStepEndedAs(typeof(Reindex), theReindex, ActorProgressTransition.Cancelled);

            // The handler returned quietly, so its message completed normally and what it had done is saved
            await ThenReindexStored(theReindex, pages: 2, finished: false);
        }
    }

    [BobcatRule("CancelStepAsync is Refused when no step is running for the actor")]
    public class cancelling_with_no_step_running(LongRunningSpecHost app) : a_long_running_step(app)
    {
        [BobcatSpec]
        public async Task cancelling_is_refused_when_no_step_is_running()
        {
            await GivenReceived(new StartReindex(theReindex));

            await WhenStepCancelled(typeof(Reindex), theReindex);

            ThenCancellationIs(ActorControlOutcome.Refused);
        }
    }

    [BobcatRule("StopAsync and PassivateAsync don't stop a running step")]
    public class a_running_step_outlives_a_stop(LongRunningSpecHost app) : a_long_running_step(app)
    {
        [BobcatSpec]
        public async Task a_stop_does_not_stop_a_running_step()
        {
            await GivenReceived(new StartReindex(theReindex));
            await GivenStepRunning(theReindex, pages: 5, page: 2);

            await WhenAskedToStop(typeof(Reindex), theReindex);

            ThenStepStillRunning(typeof(Reindex), theReindex);
            await ThenRegisteredAs(typeof(Reindex), theReindex, ActorStatus.Active);
        }
    }

    [BobcatRule("StopAsync is a message in the actor's mailbox, so it waits until the step is over")]
    public class stopping_waits_for_the_step(LongRunningSpecHost app) : a_long_running_step(app)
    {
        [BobcatSpec]
        public async Task a_stop_takes_effect_once_the_step_is_over()
        {
            await GivenReceived(new StartReindex(theReindex));
            await GivenStepRunning(theReindex, pages: 5, page: 2);
            await GivenAskedToStop(typeof(Reindex), theReindex);

            WhenStepRunsToItsEnd(theReindex);

            await ThenStepEndedAs(typeof(Reindex), theReindex, ActorProgressTransition.Completed);
            await ThenCompletedAndGone(typeof(Reindex), theReindex);
        }
    }

    [BobcatRule("PassivateAsync is a message in the actor's mailbox, so it waits until the step is over")]
    public class passivating_waits_for_the_step(LongRunningSpecHost app) : a_long_running_step(app)
    {
        [BobcatSpec]
        public async Task a_request_to_drop_the_actor_from_memory_takes_effect_once_the_step_is_over()
        {
            await GivenReceived(new StartReindex(theReindex));
            await GivenStepRunning(theReindex, pages: 5, page: 2);
            await GivenAskedToPassivate(typeof(Reindex), theReindex);

            WhenStepRunsToItsEnd(theReindex);

            await ThenStepEndedAs(typeof(Reindex), theReindex, ActorProgressTransition.Completed);
            await ThenDroppedAndRegisteredAs(typeof(Reindex), theReindex, ActorStatus.Passivated);
            await ThenReindexStored(theReindex, pages: 5, finished: true);
        }
    }

    [BobcatRule("A long-running step isn't bound by the message execution timeout")]
    public class the_execution_timeout(LongRunningSpecHost app) : a_long_running_step(app)
    {
        [BobcatSpec]
        public async Task a_step_that_outlives_the_execution_timeout_completes_and_saves_its_state()
        {
            await GivenReceived(new StartReindex(theReindex));
            await GivenStepRunning(theReindex, pages: 5, page: 2);
            await GivenStepOutlivedTheExecutionTimeout("1 second");

            WhenStepRunsToItsEnd(theReindex);

            await ThenStepEndedAs(typeof(Reindex), theReindex, ActorProgressTransition.Completed);
            await ThenReindexStored(theReindex, pages: 5, finished: true);
        }
    }

    [BobcatRule("A step that runs past an explicit [MessageTimeout] fails with a TimeoutException, and nothing the timed-out run did is saved")]
    public class an_explicit_message_timeout(LongRunningSpecHost app) : a_long_running_step(app)
    {
        [BobcatSpec]
        public async Task a_step_past_its_explicit_message_timeout_fails_and_saves_nothing()
        {
            await GivenReceived(new StartReindex(theReindex));

            await WhenStepRunsPastItsMessageTimeout(theReindex, page: 2, pages: 5);

            await ThenStepEndedAs(typeof(Reindex), theReindex, ActorProgressTransition.Failed);
            ThenStepFailedWith(typeof(Reindex), theReindex, typeof(TimeoutException));
            await ThenReindexStored(theReindex, pages: 0, finished: false);
        }
    }
}
