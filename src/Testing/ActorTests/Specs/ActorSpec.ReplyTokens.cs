using Bobcat;
using Bobcat.Engine;
using Bobcat.Runtime;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;

namespace ActorTests.Specs;

// GH-7088. The steps about answering an actor's request from outside a Wolverine handler, with the request's reply token
// and IActorRegistry.ReplyToRequestAsync()
public abstract partial class ActorSpec
{
    private readonly List<string> _replies = [];

    // ---- arrange ---------------------------------------------------------------------------

    [Given("{reply} was given with the token {signer} was sent for the contract {contract}, and was {outcome}")]
    public async Task GivenReplied(object reply, string signer, Guid contract, ActorReplyOutcome outcome)
    {
        var result = await theRegistry.ReplyToRequestAsync(SignatureDesk.TokenSentTo(signer, contract), reply, Timeout);
        SpecAssert.Check("outcome", result.Outcome, outcome);
    }

    [Given("{time} have passed, and no slot has looked for due reminders yet")]
    public void GivenElapsedUnnoticed(string time) => BobcatClock.Controllable().Advance(Elapsed.Parse(time));

    // ---- act -------------------------------------------------------------------------------

    [When("{reply} is given with the token {signer} was sent for the contract {contract}")]
    public Task WhenReplied(object reply, string signer, Guid contract) =>
        replyAsync(reply, SignatureDesk.TokenSentTo(signer, contract));

    [When("{reply} and {other} are given at the same moment with the token {signer} was sent for the contract {contract}")]
    public Task WhenRepliedTwiceAtOnce(object reply, object other, string signer, Guid contract)
    {
        var token = SignatureDesk.TokenSentTo(signer, contract);
        return Task.WhenAll(replyAsync(reply, token), replyAsync(other, token));
    }

    [When("{reply} is given with a token made up for the contract {contract}")]
    public Task WhenRepliedWithAMadeUpToken(object reply, Guid contract) =>
        replyAsync(reply, ActorReplyToken.New(reply.GetType())
            .TextFor(UriOf(typeof(Contract), contract).ToString(), Clock.GetUtcNow().Add(Contract.TimeToSign)));

    [When("{reply} is given with the text {text} for a token")]
    public Task WhenRepliedWithText(object reply, string text) => replyAsync(reply, text);

    private async Task replyAsync(object reply, string token)
    {
        string told;
        try
        {
            told = (await theRegistry.ReplyToRequestAsync(token, reply, Timeout)).Outcome.ToString();
        }
        catch (Exception e) when (e is ActorAskRefusedException or ActorAskFailedException or ActorAskTimeoutException)
        {
            told = e.GetType().Name;
        }

        lock (_replies) _replies.Add(told);
    }

    // ---- assert ----------------------------------------------------------------------------

    [Then("the caller is told {outcome}")]
    public void ThenTheReplyWas(string outcome) => SpecAssert.Check("outcome", string.Join(", ", _replies), outcome);

    [Then("one caller is told Accepted, and the other AlreadyAnswered")]
    public void ThenOneReplyWasAccepted() =>
        SpecAssert.Check("outcomes", string.Join(", ", _replies.Order(StringComparer.Ordinal)), "Accepted, AlreadyAnswered");

    [Then("the contract {contract} has the log {log}")]
    public async Task ThenTheContractLog(Guid contract, string log) =>
        SpecAssert.Check("log", string.Join("; ", (await theRegistry.StateAsync<Contract>(contract))?.Log ?? []), log);

    [Then("neither the contract {contract} nor its timeout holds the token {signer} was sent")]
    public async Task ThenTheTokenIsNotStored(Guid contract, string signer)
    {
        var token = SignatureDesk.TokenSentTo(signer, contract);
        var state = await theRuntime.SagaStorage.ReadSagaAsync(typeof(Contract).FullName!, contract, CancellationToken.None);
        SpecAssert.Fact(state != null && !state.State.GetRawText().Contains(token), "the saved contract does not hold the token");

        var timeout = (await theRegistry.RemindersAsync(UriOf(typeof(Contract), contract))).Single();
        SpecAssert.Fact(timeout.Body.Contains(signer), "the timeout holds the request");
        SpecAssert.Fact(!timeout.Body.Contains(token) && !timeout.Name.Contains(token), "the timeout does not hold the token");
    }
}
