using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// GH-6940. Request-then-continue between actors (decisions 3.1-3.4, 12/27): Actor.Request(message, timeout) queues the
// request the way ScheduleReminder() queues a reminder and returns its id; the request and its timeout are written with
// the actor's state; the reply comes back to the asking actor's own mailbox with the request's id; a late reply is still
// delivered; fan-out is a recipe on top of Request().
//
// From the Pending specifications (Planned/request_then_continue_6940.cs, now gone):
// - "asker and answerer on different nodes" and "the reply/deadline follows the asker when its slot moves" are written
//   on one node: the order's slot stops and starts again, which is what a handover does to the slot on the node that
//   takes it. Nothing about a request is held in memory, so the node it lands on does not matter
// - "a late reply is dropped" was decided against (3.3) and is not here
[BobcatFeature("Request, then continue")]
[Collection<HostOf<request_then_continue, CreditSpecHost>>]
public abstract class request_then_continue(CreditSpecHost app)
    : ActorSpec(app), IAsyncDisposable
{
    private const string TheReplyReachesTheAsker =
        "The reply to an actor's request is delivered to that actor's own mailbox";

    private readonly Guid theOrder = Guid.NewGuid();
    private readonly Guid theCustomer = Guid.NewGuid();
    private readonly Guid customerA = Guid.NewGuid();
    private readonly Guid customerB = Guid.NewGuid();
    private readonly Guid customerC = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule(TheReplyReachesTheAsker)]
    public class the_reply_reaches_the_asker(CreditSpecHost app) : request_then_continue(app)
    {
        [BobcatSpec]
        public async Task the_reply_finds_the_asking_actor_though_it_does_not_carry_its_id()
        {
            await GivenCreditAccount(theCustomer, CreditStance.Approve);

            await WhenReceived(new PlaceOrder(theOrder, theCustomer));

            await ThenTheOrderLog(theOrder, "approved for the customer");
            await ThenTheOrderIsWaitingOn(theOrder, 0);
        }

        [BobcatSpec]
        public async Task the_one_who_answers_does_not_have_to_be_an_actor()
        {
            await WhenReceived(new PlaceOrderThroughTheBureau(theOrder, theCustomer));

            ThenHandled<CheckCreditWithTheBureau>();
            await ThenTheOrderLog(theOrder, "approved for the customer");
        }

        [BobcatSpec]
        public async Task asker_and_answerer_in_one_slot()
        {
            var customer = aCustomerInTheSlotOf(theOrder, same: true);
            await GivenCreditAccount(customer, CreditStance.Approve);

            await WhenReceived(new PlaceOrder(theOrder, customer));

            ThenTheSlots(theOrder, customer, "the same");
            await ThenTheOrderLog(theOrder, "approved for the customer");
        }

        [BobcatSpec]
        public async Task asker_and_answerer_in_different_slots()
        {
            var customer = aCustomerInTheSlotOf(theOrder, same: false);
            await GivenCreditAccount(customer, CreditStance.Approve);

            await WhenReceived(new PlaceOrder(theOrder, customer));

            ThenTheSlots(theOrder, customer, "different");
            await ThenTheOrderLog(theOrder, "approved for the customer");
        }
    }

    [BobcatRule("The asking actor does not wait for the reply")]
    public class the_asker_does_not_wait(CreditSpecHost app) : request_then_continue(app)
    {
        [BobcatSpec]
        public async Task the_asker_handles_other_messages_between_the_request_and_the_reply()
        {
            await GivenCreditAccount(theCustomer, CreditStance.ApproveSlowly);
            await GivenSentWithoutWaiting(new PlaceOrder(theOrder, theCustomer));
            await GivenTheCreditCheckHasStarted(theCustomer);

            await WhenReceived(new ChangeDeliveryAddress(theOrder, "12 Elm Street"));

            await ThenTheOrderLog(theOrder, "address changed");
            await ThenTheOrderIsWaitingOn(theOrder, 1);
        }
    }

    [BobcatRule("A request and its timeout are saved with the asking actor's state, or not at all")]
    public class saved_with_the_askers_state(CreditSpecHost app) : request_then_continue(app)
    {
        [BobcatSpec]
        public async Task a_failed_message_sends_no_request_and_sets_no_timeout()
        {
            // The failure is what this specification is about, not a failure of the act
            DeadLettersFailTheAct = false;
            await GivenCreditAccount(theCustomer, CreditStance.Approve);
            await GivenReceived(new PlaceOrder(theOrder, theCustomer));

            await WhenReceived(new RecheckCreditAndFail(theOrder));

            ThenNoMessageSent<CheckCredit>();
            await ThenTheOrderHasTimeouts(theOrder, 0);
        }
    }

    [BobcatRule("Nothing about a request in flight is held in memory")]
    public class nothing_is_held_in_memory(CreditSpecHost app) : request_then_continue(app)
    {
        [BobcatSpec]
        public async Task the_reply_finds_the_asker_after_its_slot_stops_and_starts_again()
        {
            await GivenCreditAccount(theCustomer, CreditStance.ApproveSlowly);
            await GivenSentWithoutWaiting(new PlaceOrder(theOrder, theCustomer));
            await GivenTheCreditCheckHasStarted(theCustomer);
            await GivenSlotStopped(typeof(ShopOrder), theOrder);
            await GivenSlotStartedAgain(typeof(ShopOrder), theOrder);

            await WhenTheCreditAccountIsLetThrough(theCustomer);

            await ThenTheOrderLog(theOrder, "approved for the customer");
        }

        [BobcatSpec]
        public async Task the_timeout_finds_the_asker_after_its_slot_stops_and_starts_again()
        {
            GivenTheClockReads("09:00");
            await GivenCreditAccount(theCustomer, CreditStance.Silent);
            await GivenReceived(new PlaceOrder(theOrder, theCustomer));
            await GivenSlotStopped(typeof(ShopOrder), theOrder);
            await GivenSlotStartedAgain(typeof(ShopOrder), theOrder);

            await WhenElapsed("30 seconds");

            await ThenTheOrderLog(theOrder, "no credit decision in time for the customer");
        }
    }

    [BobcatRule("The asking actor handles exactly one of the reply or the news that none came in time, for a reply in time")]
    public class a_reply_or_a_timeout(CreditSpecHost app) : request_then_continue(app)
    {
        [BobcatSpec]
        public async Task no_reply_in_time_is_told_to_the_asker_once()
        {
            GivenTheClockReads("09:00");
            await GivenCreditAccount(theCustomer, CreditStance.Silent);
            await GivenReceived(new PlaceOrder(theOrder, theCustomer));

            await WhenElapsed("5 minutes");

            await ThenTheOrderLog(theOrder, "no credit decision in time for the customer");
            await ThenTheOrderHasTimeouts(theOrder, 0);
        }

        [BobcatSpec]
        public async Task a_reply_in_time_cancels_the_timeout()
        {
            GivenTheClockReads("09:00");
            await GivenCreditAccount(theCustomer, CreditStance.Approve);
            await GivenReceived(new PlaceOrder(theOrder, theCustomer));

            await WhenElapsed("5 minutes");

            await ThenTheOrderLog(theOrder, "approved for the customer");
            await ThenTheOrderHasTimeouts(theOrder, 0);
        }

        [BobcatSpec]
        public async Task the_timeout_is_cancelled_together_with_the_replys_change_to_the_state()
        {
            // The order failing to take the decision is what this specification is about, not a failure of the act
            DeadLettersFailTheAct = false;
            await GivenCreditAccount(theCustomer, CreditStance.ApproveWithAPoisonedDecision);

            await WhenReceived(new PlaceOrder(theOrder, theCustomer));

            ThenDeadLettered<CreditDecision>();
            await ThenTheOrderLog(theOrder, "");
            await ThenTheOrderHasTimeouts(theOrder, 1);
        }
    }

    [BobcatRule("An actor is still told when the request it sent was dead-lettered")]
    public class a_dead_lettered_request(CreditSpecHost app) : request_then_continue(app)
    {
        [BobcatSpec]
        public async Task the_asker_is_told_of_a_request_that_failed()
        {
            DeadLettersFailTheAct = false;
            await GivenCreditAccount(theCustomer, CreditStance.Fail);

            await WhenReceived(new PlaceOrder(theOrder, theCustomer));

            ThenDeadLettered<CheckCredit>();
            await ThenTheOrderLog(theOrder, "the credit check failed");
        }
    }

    [BobcatRule("The asking actor is told which request a reply or a missed timeout belongs to")]
    public class which_request_was_answered(CreditSpecHost app) : request_then_continue(app)
    {
        [BobcatSpec]
        public async Task two_requests_of_one_kind_in_flight_are_told_apart()
        {
            await GivenCreditAccount(customerA, CreditStance.Silent);
            await GivenCreditAccount(customerB, CreditStance.Refuse);

            await WhenReceived(new PlaceOrderWithChecks(theOrder, [customerA, customerB]));

            await ThenTheOrderLog(theOrder, "refused for B");
            await ThenTheOrderIsWaitingOn(theOrder, 1);
        }
    }

    [BobcatRule("A reply that arrives after its timeout was handled is still delivered, and the actor decides what to do with it")]
    public class a_late_reply(CreditSpecHost app) : request_then_continue(app)
    {
        [BobcatSpec]
        public async Task a_late_reply_is_still_handled_by_the_asker()
        {
            GivenTheClockReads("09:00");
            await GivenCreditAccount(theCustomer, CreditStance.ApproveSlowly);
            await GivenSentWithoutWaiting(new PlaceOrder(theOrder, theCustomer));
            await GivenTheCreditCheckHasStarted(theCustomer);
            await GivenElapsed("30 seconds");

            await WhenTheCreditAccountIsLetThrough(theCustomer);

            await ThenTheOrderLog(theOrder, "no credit decision in time for the customer; approved for the customer, late");
        }
    }

    [BobcatRule("Fan-in is a recipe on top of Request(): ask each, keep the ids, continue when every one is answered")]
    public class fan_in(CreditSpecHost app) : request_then_continue(app)
    {
        // Decision 3.4: fan-out and fan-in are a recipe, not a feature. The order calls Request() once per customer, keeps the
        // ids, and ticks each one off as its reply or its timeout arrives
        [BobcatSpec]
        public async Task an_order_continues_once_every_credit_check_is_answered()
        {
            await GivenCreditAccount(customerA, CreditStance.Approve);
            await GivenCreditAccount(customerB, CreditStance.Approve);
            await GivenCreditAccount(customerC, CreditStance.Approve);

            await WhenReceived(new PlaceOrderWithChecks(theOrder, [customerA, customerB, customerC]));

            await ThenTheOrderIsWaitingOn(theOrder, 0);
            await ThenTheOrderLogEndsWith(theOrder, "every check answered");
        }
    }

    [BobcatRule(TheReplyReachesTheAsker)]
    public class the_reply_reaches_the_asker_planned(CreditSpecHost app) : request_then_continue(app)
    {
        // Not built: two real nodes. On one node the slot stopping and starting stands for the handover (see above)
        [BobcatSpec(Pending = true)]
        public void asker_and_answerer_on_different_nodes()
        {
            // Given two nodes that share the slots between them
            // And an order on the first node asks a credit account on the second node for a credit check
            // When the credit account answers with an approval
            // Then the approval is handled by the order, in its own mailbox on the first node
        }
    }
}

/// <summary>The application of <see cref="ActorSpecHost" />, with the plain handler that answers some credit checks</summary>
public class CreditSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_credit";

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType(typeof(CreditBureau));
    }
}
