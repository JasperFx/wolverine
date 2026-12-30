using ActorTests.Specs.Activation;
using Bobcat;
using Bobcat.Xunit;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// GH-6957. A Kiosk reads its price list in OnActivated and keeps it in a member that is not saved. Its lifecycle
// methods and its handlers write what they did on a trail, in order, which is what a specification reads: a
// lifecycle method cannot write to the kiosk's saved state
[BobcatFeature("An actor's OnActivated method")]
[Collection<HostOf<an_actors_on_activated_method, KioskSpecHost>>]
public abstract class an_actors_on_activated_method(KioskSpecHost app) : ActorSpec(app), IAsyncDisposable
{
    private const string EachTime =
        "OnActivated runs each time a copy of the actor comes into memory, before the next message that copy handles";

    private readonly Guid theKiosk = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule(EachTime)]
    public class each_time_a_copy_comes_into_memory(KioskSpecHost app) : an_actors_on_activated_method(app)
    {
        [BobcatSpec]
        public async Task on_activated_runs_before_the_message_that_loads_the_actor()
        {
            await GivenKioskOpen(theKiosk);
            await GivenKioskSold(theKiosk, "coffee");
            await GivenPassivated(typeof(Kiosk), theKiosk);

            await WhenReceived(new SellItem(theKiosk, "tea"));

            await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnPassivating", "OnActivated", "sold tea");
            await ThenKioskSold(theKiosk, "coffee, tea", 6.25m);
        }

        [BobcatSpec]
        public async Task on_activated_runs_for_an_actor_its_slot_loaded_when_the_slot_started()
        {
            await GivenKioskOpen(theKiosk);
            await GivenKioskSold(theKiosk, "coffee");
            await GivenSlotGivenUp(typeof(Kiosk), theKiosk);
            await GivenSlotHasItsNextOwner(typeof(Kiosk), theKiosk);
            ThenInMemory(typeof(Kiosk), theKiosk);

            await WhenReceived(new SellItem(theKiosk, "tea"));

            await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnPassivating", "OnActivated", "sold tea");
            await ThenKioskSold(theKiosk, "coffee, tea", 6.25m);
        }

        [BobcatSpec]
        public async Task on_activated_runs_again_after_a_failed_message_threw_the_copy_away()
        {
            DeadLettersFailTheAct = false;
            await GivenKioskOpen(theKiosk);
            await GivenKioskSold(theKiosk, "coffee");

            // There is no price for an anchovy, so this sale fails, and the kiosk's copy in memory is thrown away
            await WhenReceived(new SellItem(theKiosk, "anchovy"));
            ThenDeadLettered<SellItem>();

            await WhenReceived(new SellItem(theKiosk, "tea"));

            await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnActivated", "sold tea");
            await ThenKioskSold(theKiosk, "coffee, tea", 6.25m);
        }

        [BobcatSpec]
        public async Task on_activated_runs_on_the_copy_an_invoked_message_loads_for_itself()
        {
            await GivenKioskOpen(theKiosk);
            await GivenKioskSold(theKiosk, "coffee");

            // InvokeAsync() runs outside the kiosk's mailbox, against a copy of its own from storage
            await WhenInvoked(new SellItem(theKiosk, "tea"));

            ThenInvokeSucceeded();
            await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnActivated", "sold tea");
            await ThenKioskSold(theKiosk, "coffee, tea", 6.25m);
        }
    }

    [BobcatRule("OnActivated runs once for a copy: an actor that stays in memory is not activated again")]
    public class once_for_a_copy(KioskSpecHost app) : an_actors_on_activated_method(app)
    {
        [BobcatSpec]
        public async Task on_activated_does_not_run_again_while_the_actor_stays_in_memory()
        {
            await GivenKioskOpen(theKiosk);
            await GivenKioskSold(theKiosk, "coffee");

            await WhenReceived(new SellItem(theKiosk, "tea"));

            await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "sold tea");
        }
    }

    [BobcatRule("Start creates an actor and runs without OnActivated, which runs before the new actor's next message")]
    public class a_new_actor(KioskSpecHost app) : an_actors_on_activated_method(app)
    {
        [BobcatSpec]
        public async Task a_new_actor_is_activated_before_the_first_message_after_the_one_that_created_it()
        {
            await WhenReceived(new OpenKiosk(theKiosk));
            ThenNothingRanSinceTheKioskOpened(theKiosk);

            await WhenReceived(new SellItem(theKiosk, "coffee"));

            await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee");
        }
    }

    [BobcatRule("OnActivated runs in the actor's own turn, so it never runs beside one of the actor's messages")]
    public class in_the_actors_own_turn(KioskSpecHost app) : an_actors_on_activated_method(app)
    {
        [BobcatSpec]
        public async Task no_message_is_handled_while_on_activated_is_running()
        {
            await GivenKioskOpen(theKiosk);
            GivenSlowActivation(theKiosk, 300);

            await WhenSentOneAfterAnother(new SellItem(theKiosk, "coffee"), new SellItem(theKiosk, "tea"));

            // OnActivated writes on the trail as it ends, so a sale handled beside it would come first
            await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "sold tea");
        }
    }

    [BobcatRule("A failure in OnActivated is the failure of the message that follows: its handler is not called, and the copy is not kept")]
    public class a_failed_on_activated(KioskSpecHost app) : an_actors_on_activated_method(app)
    {
        [BobcatSpec]
        public async Task a_message_whose_actor_cannot_be_activated_is_not_handled()
        {
            DeadLettersFailTheAct = false;
            await GivenKioskOpen(theKiosk);
            await GivenKioskSold(theKiosk, "coffee");
            await GivenPassivated(typeof(Kiosk), theKiosk);
            GivenThePriceListCannotBeRead(2, theKiosk);

            // SellItem is retried once for a price list that cannot be read, and then dead-lettered
            await WhenReceived(new SellItem(theKiosk, "tea"));

            ThenDeadLettered<SellItem>();
            await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnPassivating", "OnActivated failed", "OnActivated failed");
            await ThenKioskSold(theKiosk, "coffee", 3.50m);
            ThenNotInMemory(typeof(Kiosk), theKiosk);
        }
    }

    [BobcatRule("A failure in OnActivated follows the message's own error handling: a retry loads the actor and runs OnActivated again")]
    public class retrying_a_failed_on_activated(KioskSpecHost app) : an_actors_on_activated_method(app)
    {
        [BobcatSpec]
        public async Task a_retry_after_a_failed_on_activated_activates_the_actor_again()
        {
            await GivenKioskOpen(theKiosk);
            await GivenKioskSold(theKiosk, "coffee");
            await GivenPassivated(typeof(Kiosk), theKiosk);
            GivenThePriceListCannotBeRead(1, theKiosk);

            await WhenReceived(new SellItem(theKiosk, "tea"));

            ThenRetried();
            await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnPassivating", "OnActivated failed", "OnActivated", "sold tea");
            await ThenKioskSold(theKiosk, "coffee, tea", 6.25m);
        }
    }

    [BobcatRule("OnActivated saves nothing: a change it makes to the actor's saved state is gone when the message that follows fails")]
    public class a_change_followed_by_a_failure(KioskSpecHost app) : an_actors_on_activated_method(app)
    {
        // CHANGED from the Pending specification, which had the slot's background load run the activation code. The
        // slot's load does not run OnActivated: it runs before the next message, in that message's turn. So what is
        // specified is that the activation saves nothing by itself
        [BobcatSpec]
        public async Task a_state_change_made_in_on_activated_is_not_stored_by_the_activation()
        {
            DeadLettersFailTheAct = false;
            await GivenKioskOpen(theKiosk);
            await GivenKioskSold(theKiosk, "coffee");
            await GivenPassivated(typeof(Kiosk), theKiosk);
            GivenActivationChangesSavedState(theKiosk);

            await WhenReceived(new SellItem(theKiosk, "anchovy"));

            ThenDeadLettered<SellItem>();
            await ThenKioskRestocks(theKiosk, 0);
        }
    }

    [BobcatRule("A change OnActivated makes to the actor's saved state is saved with the actor when the message that follows succeeds, so OnActivated should leave saved state alone")]
    public class a_change_followed_by_a_success(KioskSpecHost app) : an_actors_on_activated_method(app)
    {
        [BobcatSpec]
        public async Task a_state_change_made_in_on_activated_is_stored_by_the_message_that_follows()
        {
            await GivenKioskOpen(theKiosk);
            await GivenKioskSold(theKiosk, "coffee");
            await GivenPassivated(typeof(Kiosk), theKiosk);
            GivenActivationChangesSavedState(theKiosk);

            await WhenReceived(new SellItem(theKiosk, "tea"));

            await ThenKioskRestocks(theKiosk, 1);
        }
    }
}
