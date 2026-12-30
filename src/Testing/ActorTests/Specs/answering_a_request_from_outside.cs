using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// GH-7088. A request-then-continue request (GH-6940) answered by somebody who is not a Wolverine handler: a person with a
// link, or another company's webhook. Request<TRequest, TReply>() hands the request a reply token, and
// IActorRegistry.ReplyToRequestAsync() answers the request with it. How it looks behind an HTTP endpoint is the callback
// token recipe's (Recipes/callback_tokens.cs), and from another node TwoNodes/answering_a_request_from_another_node.cs
[BobcatFeature("Answering a request from outside")]
[Collection<HostOf<answering_a_request_from_outside, ContractSpecHost>>]
public abstract class answering_a_request_from_outside(ContractSpecHost app)
    : ActorSpec(app)
{
    private readonly Guid theContract = Guid.NewGuid();

    [BobcatRule("A reply given with a request's token is handled as any reply to the request is, and cancels its timeout")]
    public class a_reply_given_with_a_token(ContractSpecHost app) : answering_a_request_from_outside(app)
    {
        [BobcatSpec]
        public async Task the_reply_is_handled_by_the_actor_that_made_the_request()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new SendContract(theContract, "Ann"));

            await WhenReplied(new ContractSigned("Ann Smith"), "Ann", theContract);

            ThenTheReplyWas("Accepted");
            await ThenTheContractLog(theContract, "Ann signed as Ann Smith");
            await ThenNoReminders(typeof(Contract), theContract);
        }

        [BobcatSpec]
        public async Task an_answered_request_does_not_time_out()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new SendContract(theContract, "Ann"));
            await GivenReplied(new ContractSigned("Ann Smith"), "Ann", theContract, ActorReplyOutcome.Accepted);

            await WhenElapsed("4 days");

            await ThenTheContractLog(theContract, "Ann signed as Ann Smith");
        }

        [BobcatSpec]
        public async Task each_token_answers_the_request_it_was_made_for()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));
            await GivenReceived(new SendContract(theContract, "Bob"));

            await WhenReplied(new ContractSigned("B. Jones"), "Bob", theContract);

            ThenTheReplyWas("Accepted");
            await ThenTheContractLog(theContract, "Bob signed as B. Jones");
        }
    }

    [BobcatRule("A token is good for one reply")]
    public class one_reply_for_each_token(ContractSpecHost app) : answering_a_request_from_outside(app)
    {
        [BobcatSpec]
        public async Task a_second_reply_with_the_same_token_is_refused()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));
            await GivenReplied(new ContractSigned("Ann Smith"), "Ann", theContract, ActorReplyOutcome.Accepted);

            await WhenReplied(new ContractSigned("somebody else"), "Ann", theContract);

            ThenTheReplyWas("AlreadyAnswered");
            await ThenTheContractLog(theContract, "Ann signed as Ann Smith");
        }

        [BobcatSpec]
        public async Task of_two_replies_at_the_same_moment_one_is_accepted()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));

            await WhenRepliedTwiceAtOnce(new ContractSigned("Ann Smith"), new ContractSigned("Ann Smith"), "Ann", theContract);

            ThenOneReplyWasAccepted();
            await ThenTheContractLog(theContract, "Ann signed as Ann Smith");
        }
    }

    [BobcatRule("A token that nobody handed out is refused")]
    public class a_token_nobody_handed_out(ContractSpecHost app) : answering_a_request_from_outside(app)
    {
        [BobcatSpec]
        public async Task a_made_up_token_is_refused()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));

            await WhenRepliedWithAMadeUpToken(new ContractSigned("Mallory"), theContract);

            ThenTheReplyWas("UnknownToken");
            await ThenTheContractLog(theContract, "");
        }

        [BobcatSpec]
        public async Task text_that_is_not_a_token_is_refused()
        {
            await WhenRepliedWithText(new ContractSigned("Mallory"), "not a token");

            ThenTheReplyWas("UnknownToken");
        }

        [BobcatSpec]
        public async Task the_token_of_an_actor_that_has_completed_is_no_longer_known()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));
            await GivenReceived(new ArchiveContract(theContract));

            await WhenReplied(new ContractSigned("Ann Smith"), "Ann", theContract);

            ThenTheReplyWas("UnknownToken");
        }
    }

    [BobcatRule("A token is good until its request times out")]
    public class until_the_timeout(ContractSpecHost app) : answering_a_request_from_outside(app)
    {
        [BobcatSpec]
        public async Task a_reply_after_the_timeout_was_handled_is_refused()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new SendContract(theContract, "Ann"));
            await GivenElapsed("3 days");

            await WhenReplied(new ContractSigned("Ann Smith"), "Ann", theContract);

            ThenTheReplyWas("TimedOut");
            await ThenTheContractLog(theContract, "Ann did not sign in time");
        }

        [BobcatSpec]
        public async Task a_reply_after_the_time_is_up_is_refused_before_the_timeout_was_handled()
        {
            GivenTheClockReads("09:00");
            await GivenReceived(new SendContract(theContract, "Ann"));
            GivenElapsedUnnoticed("3 days");

            await WhenReplied(new ContractSigned("Ann Smith"), "Ann", theContract);

            ThenTheReplyWas("TimedOut");
            await ThenTheContractLog(theContract, "");
        }
    }

    [BobcatRule("A token only takes the type of reply its request was made for")]
    public class the_type_of_the_reply(ContractSpecHost app) : answering_a_request_from_outside(app)
    {
        [BobcatSpec]
        public async Task a_reply_of_another_type_is_refused()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));

            await WhenReplied(new ContractWithdrawn("too slow"), "Ann", theContract);

            ThenTheReplyWas("WrongReplyType");
            await ThenTheContractLog(theContract, "");
        }
    }

    [BobcatRule("A reply that was not accepted leaves the token good")]
    public class a_reply_that_was_not_accepted(ContractSpecHost app) : answering_a_request_from_outside(app)
    {
        [BobcatSpec]
        public async Task a_reply_of_the_right_type_is_accepted_after_one_of_the_wrong_type()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));
            await GivenReplied(new ContractWithdrawn("too slow"), "Ann", theContract, ActorReplyOutcome.WrongReplyType);

            await WhenReplied(new ContractSigned("Ann Smith"), "Ann", theContract);

            ThenTheReplyWas("Accepted");
        }

        [BobcatSpec]
        public async Task the_caller_is_told_when_the_actors_handler_failed()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));

            await WhenReplied(new ContractSigned("Ann Smith", Smudged: true), "Ann", theContract);
            await WhenReplied(new ContractSigned("Ann Smith"), "Ann", theContract);

            ThenTheReplyWas("ActorAskFailedException, Accepted");
            await ThenTheContractLog(theContract, "Ann signed as Ann Smith");
        }

        [BobcatSpec]
        public async Task a_paused_actor_takes_no_reply_until_it_is_resumed()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));
            await GivenPaused(typeof(Contract), theContract, "under review");

            await WhenReplied(new ContractSigned("Ann Smith"), "Ann", theContract);
            await WhenResumed(typeof(Contract), theContract);
            await WhenReplied(new ContractSigned("Ann Smith"), "Ann", theContract);

            ThenTheReplyWas("ActorAskRefusedException, Accepted");
            await ThenTheContractLog(theContract, "Ann signed as Ann Smith");
        }
    }

    [BobcatRule("Only a hash of a token is stored")]
    public class what_is_stored_of_a_token(ContractSpecHost app) : answering_a_request_from_outside(app)
    {
        [BobcatSpec]
        public async Task the_token_is_not_kept_with_the_actor()
        {
            await WhenReceived(new SendContract(theContract, "Ann"));

            await ThenTheTokenIsNotStored(theContract, "Ann");
        }
    }

    [BobcatRule("Nothing about a token is held in memory")]
    public class a_token_outlives_its_slots_owner(ContractSpecHost app) : answering_a_request_from_outside(app)
    {
        [BobcatSpec]
        public async Task a_token_is_good_after_the_actors_slot_stops_and_starts_again()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));
            await GivenSlotStopped(typeof(Contract), theContract);
            await GivenSlotStartedAgain(typeof(Contract), theContract);

            await WhenReplied(new ContractSigned("Ann Smith"), "Ann", theContract);

            ThenTheReplyWas("Accepted");
            await ThenTheContractLog(theContract, "Ann signed as Ann Smith");
        }

        [BobcatSpec]
        public async Task a_used_token_is_refused_after_the_actors_slot_stops_and_starts_again()
        {
            await GivenReceived(new SendContract(theContract, "Ann"));
            await GivenReplied(new ContractSigned("Ann Smith"), "Ann", theContract, ActorReplyOutcome.Accepted);
            await GivenSlotStopped(typeof(Contract), theContract);
            await GivenSlotStartedAgain(typeof(Contract), theContract);

            await WhenReplied(new ContractSigned("somebody else"), "Ann", theContract);

            ThenTheReplyWas("AlreadyAnswered");
        }
    }

    [BobcatRule("A Wolverine handler can still answer a request that has a token, and then the token is used")]
    public class answered_by_a_handler(ContractSpecHost app) : answering_a_request_from_outside(app)
    {
        [BobcatSpec]
        public async Task a_handlers_reply_answers_the_request()
        {
            await GivenReceived(new SendContract(theContract, SignatureDesk.OnFile));

            await WhenReplied(new ContractSigned("somebody else"), SignatureDesk.OnFile, theContract);

            ThenTheReplyWas("AlreadyAnswered");
            await ThenTheContractLog(theContract, "the notary signed as a stamp");
            await ThenNoReminders(typeof(Contract), theContract);
        }
    }
}

/// <summary>The application of <see cref="ActorSpecHost" />, with the handler that reaches a contract's signers</summary>
public class ContractSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_contracts";

    protected override void Configure(WolverineOptions opts)
    {
        opts.Discovery.IncludeType(typeof(SignatureDesk));
    }
}
