using ActorTests.Specs.Conflicts;
using Bobcat;
using Bobcat.Xunit;
using JasperFx;

namespace ActorTests.Specs;

// GH-7023. Every actor message gets one immediate retry of its own for a version conflict, against a fresh load of the
// actor. After that, the application's own error handling for a ConcurrencyException decides, as for any other message
[BobcatFeature("An actor's version conflicts")]
public class an_actors_version_conflicts(TurnstileSpecHost app) : ActorSpec(app), IClassFixture<TurnstileSpecHost>
{
    private readonly Guid theTurnstile = Guid.NewGuid();

    [BobcatSpec(Rule = "After an actor's own retry for a version conflict, the application's own error handling decides")]
    public async Task a_message_that_loses_once_is_handled_on_the_actors_own_retry()
    {
        await GivenReceived(new InstallTurnstile(theTurnstile));
        GivenAnotherWriterWins(theTurnstile, 1);

        await WhenReceived(new PassTurnstile(theTurnstile));

        ThenAttempted<PassTurnstile>(2);
        await ThenPassages(theTurnstile, 1);
    }

    [BobcatSpec(Rule = "After an actor's own retry for a version conflict, the application's own error handling decides")]
    public async Task a_message_that_loses_twice_is_handled_by_the_applications_retries()
    {
        await GivenReceived(new InstallTurnstile(theTurnstile));
        GivenAnotherWriterWins(theTurnstile, 2);

        await WhenReceived(new PassTurnstile(theTurnstile));

        ThenAttempted<PassTurnstile>(3);
        ThenNotDeadLettered<PassTurnstile>();
        await ThenPassages(theTurnstile, 1);
    }

    [BobcatSpec(Rule = "After an actor's own retry for a version conflict, the application's own error handling decides")]
    public async Task a_message_that_outlasts_the_applications_retries_is_dead_lettered()
    {
        // The dead letter is what this specification is about, not a failure of the act
        DeadLettersFailTheAct = false;

        await GivenReceived(new InstallTurnstile(theTurnstile));
        GivenAnotherWriterWins(theTurnstile, 10);

        await WhenReceived(new PassTurnstile(theTurnstile));

        // The actor's own retry on the first attempt, then the application's five retries up to the fifth attempt
        ThenAttempted<PassTurnstile>(6);
        ThenDeadLettered<PassTurnstile, ConcurrencyException>();
        await ThenPassages(theTurnstile, 0);
    }

    [Given("another writer saves the turnstile {id} first, {times} time(s) in a row")]
    public void GivenAnotherWriterWins(Guid id, int times) => RivalWriter.WinsNext(id, times);

    [Then("the turnstile {id} has counted {count} passage(s)")]
    public async Task ThenPassages(Guid id, int count)
    {
        var turnstile = await storedActorStateAsync<Turnstile>(id);
        SpecAssert.Check("passages", turnstile?.Passages ?? -1, count);
    }
}
