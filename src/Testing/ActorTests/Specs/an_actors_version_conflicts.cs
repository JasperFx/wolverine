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
    public async Task a_message_that_loses_once_is_handled_on_its_second_attempt()
    {
        await GivenReceived(new InstallTurnstile(theTurnstile));
        GivenAnotherWriterWins(theTurnstile, 1);

        await WhenReceived(new PassTurnstile(theTurnstile));

        ThenAttempted<PassTurnstile>(2);
        await ThenPassages(theTurnstile, 1);
    }

    [BobcatSpec(Rule = "After an actor's own retry for a version conflict, the application's own error handling decides")]
    public async Task a_message_that_loses_twice_is_retried_by_the_application_rule()
    {
        await GivenReceived(new InstallTurnstile(theTurnstile));
        GivenAnotherWriterWins(theTurnstile, 2);

        await WhenReceived(new PassTurnstile(theTurnstile));

        ThenAttempted<PassTurnstile>(3);
        ThenNotDeadLettered<PassTurnstile>();
        await ThenPassages(theTurnstile, 1);
    }

    [BobcatSpec(Rule = "After an actor's own retry for a version conflict, the application's own error handling decides")]
    public async Task a_message_that_outlasts_the_application_rule_is_dead_lettered()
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

// GH-7056. A node that hangs and wakes up after its slot moved goes on reading the slot next to the new owner unless the
// database queue fence keeps it off, which it does by default in Balanced mode on PostgreSQL, SQL Server and MySQL
// queues since 7.5. Both nodes then hold the same actor, and their saves conflict. The rival writer stands in for the
// other node here. With the fence on, that second owner never reads the slot ("The database queue fence of a Balanced
// actor cluster", "The hung-owner fence of a database queue slot"); with it turned off, what happens to a message whose
// save loses twice is up to the application's own rule for a ConcurrencyException, and without one it is dead-lettered.
// The chaos rig found exactly that: 49 dead letters in an unfenced cluster, none with the fence on
[BobcatFeature("An actor's version conflicts")]
public class an_actors_version_conflicts_without_a_rule(TurnstileWithoutARuleSpecHost app)
    : ActorSpec(app), IClassFixture<TurnstileWithoutARuleSpecHost>
{
    private readonly Guid theTurnstile = Guid.NewGuid();

    [BobcatSpec(Rule = "Without a rule of the application's own, a message that loses its version check a second time is dead-lettered")]
    public async Task a_message_that_loses_twice_without_an_application_rule_is_dead_lettered()
    {
        // The dead letter is what this specification is about, not a failure of the act
        DeadLettersFailTheAct = false;

        await GivenReceived(new InstallTurnstile(theTurnstile));
        GivenAnotherWriterWins(theTurnstile, 2);

        await WhenReceived(new PassTurnstile(theTurnstile));

        // The first attempt, then the actor's own retry against a fresh load
        ThenAttempted<PassTurnstile>(2);
        ThenDeadLettered<PassTurnstile, ConcurrencyException>();
        await ThenPassages(theTurnstile, 0);
    }

    [BobcatSpec(Rule = "Without a rule of the application's own, a message that loses its version check a second time is dead-lettered")]
    public async Task a_message_that_loses_once_without_an_application_rule_is_still_handled()
    {
        await GivenReceived(new InstallTurnstile(theTurnstile));
        GivenAnotherWriterWins(theTurnstile, 1);

        await WhenReceived(new PassTurnstile(theTurnstile));

        ThenAttempted<PassTurnstile>(2);
        ThenNotDeadLettered<PassTurnstile>();
        await ThenPassages(theTurnstile, 1);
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
