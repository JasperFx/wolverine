using ActorTests.Specs.Outages;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Core;
using Npgsql;
using Wolverine;

namespace ActorTests.Specs;

// GH-7092. Wolverine retries no message of an actor because the database could not be reached: that is the
// application's configuration. What happens without a rule, what the rule changes, and what a waiting retry does to the
// actor's turn, its mailbox and the order of its messages
[BobcatFeature("An unreachable database without a rule")]
[Collection<HostOf<an_unreachable_database_without_a_rule, OutageWithoutARuleSpecHost>>]
public abstract class an_unreachable_database_without_a_rule(OutageWithoutARuleSpecHost app)
    : ActorSpec(app)
{
    private readonly Guid thePallet = Guid.NewGuid();
    private readonly Guid theCrate = Guid.NewGuid();
    private readonly Guid theRoute = Guid.NewGuid();

    [BobcatRule("Without a rule, one failed attempt sends an actor's message to the dead letter queue")]
    public class one_attempt_only(OutageWithoutARuleSpecHost app) : an_unreachable_database_without_a_rule(app)
    {
        [BobcatSpec]
        public async Task a_message_is_dead_lettered_after_one_attempt()
        {
            // The dead letter is what this specification is about, not a failure of the act
            DeadLettersFailTheAct = false;

            await GivenReceived(new RegisterPallet(thePallet));
            GivenUnreachable(1, thePallet);

            await WhenReceived(new ScanPallet(thePallet, "Austin"));

            ThenAttempted<ScanPallet>(1);
            ThenDeadLettered<ScanPallet, NpgsqlException>();
            await ThenNoPalletScans(thePallet);
        }
    }

    [BobcatRule("An actor that drives itself stops when its next step is dead-lettered, and goes on once the step is replayed")]
    public class an_actor_that_drives_itself(OutageWithoutARuleSpecHost app) : an_unreachable_database_without_a_rule(app)
    {
        [BobcatSpec]
        public async Task a_dead_lettered_step_stops_the_route_until_it_is_replayed()
        {
            DeadLettersFailTheAct = false;
            GivenUnreachableAfter(1, theRoute, 1);

            await WhenReceived(new StartRoute(theRoute, 3));

            ThenDeadLettered<VisitNextStop, NpgsqlException>();
            await ThenRouteStopped(theRoute, 1);

            await WhenReplayed(typeof(VisitNextStop));

            await ThenRouteVisits(theRoute, 3);
            await ThenInTheDeadLetterQueue(0, typeof(VisitNextStop));
        }
    }

    [BobcatRule("A rule on one actor type covers that type's messages")]
    public class a_rule_on_one_actor_type(OutageWithoutARuleSpecHost app) : an_unreachable_database_without_a_rule(app)
    {
        [BobcatSpec]
        public async Task an_actor_type_with_a_rule_of_its_own_is_retried()
        {
            Timeout = 30.Seconds();
            await GivenReceived(new RegisterCrate(theCrate));
            GivenUnreachable(2, theCrate);

            await WhenReceived(new ScanCrate(theCrate, "Austin"));

            ThenAttempted<ScanCrate>(3);
            ThenNotDeadLettered<ScanCrate>();
            await ThenCrateScans(theCrate, "Austin");
        }
    }
}

[BobcatFeature("An unreachable database with a rule")]
[Collection<HostOf<an_unreachable_database_with_a_rule, OutageSpecHost>>]
public abstract class an_unreachable_database_with_a_rule : ActorSpec, IAsyncDisposable
{
    private readonly Guid thePallet = Guid.NewGuid();
    private readonly Guid theRoute = Guid.NewGuid();

    protected an_unreachable_database_with_a_rule(OutageSpecHost app) : base(app)
    {
        Timeout = 30.Seconds();
    }

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule("With a rule, the message is tried again until the database answers, and is applied once")]
    public class retried_until_the_database_answers(OutageSpecHost app) : an_unreachable_database_with_a_rule(app)
    {
        [BobcatSpec]
        public async Task a_message_outlasts_a_short_outage()
        {
            await GivenReceived(new RegisterPallet(thePallet));
            GivenUnreachable(2, thePallet);

            await WhenReceived(new ScanPallet(thePallet, "Austin"));

            ThenAttempted<ScanPallet>(3);
            ThenNotDeadLettered<ScanPallet>();
            await ThenPalletScans(thePallet, "Austin");
        }
    }

    [BobcatRule("An actor that drives itself goes on after a short outage")]
    public class an_actor_that_drives_itself(OutageSpecHost app) : an_unreachable_database_with_a_rule(app)
    {
        [BobcatSpec]
        public async Task a_route_outlasts_a_short_outage()
        {
            GivenUnreachableAfter(2, theRoute, 1);

            await WhenReceived(new StartRoute(theRoute, 3));

            ThenNotDeadLettered<VisitNextStop>();
            await ThenRouteVisits(theRoute, 3);
        }
    }

    [BobcatRule("A message waiting for its retry keeps the actor's turn: later messages wait behind it, in order")]
    public class the_actors_turn(OutageSpecHost app) : an_unreachable_database_with_a_rule(app)
    {
        [BobcatSpec]
        public async Task later_messages_wait_behind_the_retry()
        {
            await GivenReceived(new RegisterPallet(thePallet));
            GivenUnreachable(2, thePallet);
            await GivenWaitingForItsRetry(new ScanPallet(thePallet, "Austin"), 2);

            await WhenSentWithoutWaiting(new ScanPallet(thePallet, "Dallas"));

            await ThenPalletScans(thePallet, "Austin, Dallas");
            ThenAttemptsNumbered(thePallet, "1, 2, 3, 1");
        }
    }

    [BobcatRule("Other actors in the slot are handled while one waits for its retry")]
    public class other_actors_in_the_slot(OutageSpecHost app) : an_unreachable_database_with_a_rule(app)
    {
        [BobcatSpec]
        public async Task another_actor_in_the_slot_does_not_wait()
        {
            var theNeighbour = IdInTheSameSlotAs(typeof(Pallet), thePallet);
            await GivenReceived(new RegisterPallet(thePallet));
            await GivenReceived(new RegisterPallet(theNeighbour));
            GivenUnreachable(3, thePallet);
            await GivenWaitingForItsRetry(new ScanPallet(thePallet, "Austin"), 3);

            await WhenHandledMeanwhile(new ScanPallet(theNeighbour, "Dallas"), thePallet);

            await ThenPalletScans(thePallet, "Austin");
        }
    }

    [BobcatRule("The mailbox limit applies to the messages that wait behind the retry")]
    public class the_mailbox_limit(OutageSpecHost app) : an_unreachable_database_with_a_rule(app)
    {
        [BobcatSpec]
        public async Task a_message_over_the_mailbox_limit_is_turned_away()
        {
            await GivenReceived(new RegisterPallet(thePallet));
            GivenUnreachable(3, thePallet);
            await GivenWaitingForItsRetry(new ScanPallet(thePallet, "Austin"), 3);
            await GivenWaitingBehind(new ScanPallet(thePallet, "Dallas"));
            await GivenWaitingBehind(new ScanPallet(thePallet, "Tulsa"));

            // The limit is two waiting messages
            await WhenSentWithoutWaiting(new ScanPallet(thePallet, "Wichita"));

            await ThenInTheDeadLetterQueue(1, typeof(ScanPallet));
            await ThenPalletScans(thePallet, "Austin, Dallas, Tulsa");
        }
    }

    [BobcatRule("An actor is not passivated while a message waits for its retry")]
    public class no_passivation_during_the_wait(OutageSpecHost app) : an_unreachable_database_with_a_rule(app)
    {
        [BobcatSpec]
        public async Task an_idle_timeout_does_not_drop_the_retry()
        {
            await GivenReceived(new RegisterPallet(thePallet));
            GivenUnreachable(2, thePallet);
            await GivenWaitingForItsRetry(new ScanPallet(thePallet, "Austin"), 2);
            await GivenWaitingBehind(new ScanPallet(thePallet, "Dallas"));

            // The pallet's idle timeout is one minute
            await WhenIdleFor(typeof(Pallet), thePallet, 5);

            await ThenPalletScans(thePallet, "Austin, Dallas");
            ThenAttemptsNumbered(thePallet, "1, 2, 3, 1");
        }
    }

    [BobcatRule("A node that gives the slot up lets the waiting message finish first, and the messages behind it go to the slot's next owner")]
    public class a_slot_given_up_during_the_wait(OutageSpecHost app) : an_unreachable_database_with_a_rule(app)
    {
        [BobcatSpec]
        public async Task a_handover_waits_for_the_retry()
        {
            await GivenReceived(new RegisterPallet(thePallet));
            GivenUnreachable(3, thePallet);
            await GivenWaitingForItsRetry(new ScanPallet(thePallet, "Austin"), 3);
            await GivenWaitingBehind(new ScanPallet(thePallet, "Dallas"));

            await WhenSlotGivenUpDuringACooldown(thePallet);
            ThenAttemptsNumbered(thePallet, "1, 2, 3, 4");

            await WhenSlotGetsItsNextOwner(typeof(Pallet), thePallet);

            await ThenPalletScans(thePallet, "Austin, Dallas");
            ThenAttemptsNumbered(thePallet, "1, 2, 3, 4, 1");
        }
    }
}

[BobcatFeature("An unreachable database with a rule for actors only")]
[BobcatRule("A policy can put the rule on every actor, and on nothing else")]
public class an_unreachable_database_with_a_rule_for_actors(OutageActorPolicySpecHost app)
    : ActorSpec(app), IClassFixture<OutageActorPolicySpecHost>
{
    private readonly Guid thePallet = Guid.NewGuid();

    [BobcatSpec]
    public async Task an_actors_message_is_retried()
    {
        Timeout = 30.Seconds();
        await GivenReceived(new RegisterPallet(thePallet));
        GivenUnreachable(2, thePallet);

        await WhenReceived(new ScanPallet(thePallet, "Austin"));

        ThenAttempted<ScanPallet>(3);
        ThenNotDeadLettered<ScanPallet>();
        await ThenPalletScans(thePallet, "Austin");
    }

    [BobcatSpec]
    public async Task a_message_of_another_handler_is_not()
    {
        DeadLettersFailTheAct = false;
        GivenUnreachable(1, thePallet);

        await WhenReceived(new TellCustomer(thePallet));

        ThenAttempted<TellCustomer>(1);
        ThenDeadLettered<TellCustomer, NpgsqlException>();
    }
}

[BobcatFeature("An unreachable database with a scheduled retry")]
[BobcatRule("A scheduled retry gives the actor's turn away, so later messages overtake it")]
public class an_unreachable_database_with_a_scheduled_retry(OutageScheduledRetrySpecHost app)
    : ActorSpec(app), IClassFixture<OutageScheduledRetrySpecHost>
{
    private readonly Guid thePallet = Guid.NewGuid();

    [BobcatSpec]
    public async Task later_messages_overtake_a_scheduled_retry()
    {
        await GivenReceived(new RegisterPallet(thePallet));
        GivenUnreachable(1, thePallet);
        await GivenWaitingForItsRetry(new ScanPallet(thePallet, "Austin"), 1);

        await WhenSentWithoutWaiting(new ScanPallet(thePallet, "Dallas"));

        await ThenPalletScans(thePallet, "Dallas, Austin");
    }
}
