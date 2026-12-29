using ActorTests.Specs.Activation;
using Bobcat;
using Bobcat.Xunit;
using JasperFx.Resources;
using Wolverine.Actors;
using Wolverine.Bobcat;

namespace ActorTests.Specs;

// GH-6957. The Kiosk of an_actors_on_activated_method, whose OnPassivating forgets the price list. Kiosks are
// passivated after 10 minutes idle in this application
[BobcatFeature("An actor's OnPassivating method")]
public class an_actors_on_passivating_method(KioskSpecHost app) : ActorSpec(app), IClassFixture<KioskSpecHost>, IAsyncDisposable
{
    private const string Orderly =
        "OnPassivating runs when the actor leaves memory in an orderly way: idle passivation, an operator's passivation, the limit on loaded actors, and a graceful handover";

    private const string BestEffort =
        "OnPassivating is best effort: it does not run when a failed message throws the actor's copy away, nor when the actor's slot loses its fence";

    private readonly Guid theKiosk = Guid.NewGuid();

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec(Rule = Orderly)]
    public async Task on_passivating_runs_on_idle_passivation()
    {
        await GivenKioskOpen(theKiosk);
        await GivenKioskSold(theKiosk, "coffee");

        await WhenIdleFor(typeof(Kiosk), theKiosk, 10);

        await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnPassivating");
        ThenNotInMemory(typeof(Kiosk), theKiosk);
        await ThenRegisteredAs(typeof(Kiosk), theKiosk, ActorStatus.Passivated);
    }

    [BobcatSpec(Rule = Orderly)]
    public async Task on_passivating_runs_when_an_operator_drops_the_actor_from_memory()
    {
        await GivenKioskOpen(theKiosk);
        await GivenKioskSold(theKiosk, "coffee");

        await WhenPassivated(typeof(Kiosk), theKiosk);

        await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnPassivating");
        await ThenRegisteredAs(typeof(Kiosk), theKiosk, ActorStatus.Passivated);
    }

    [BobcatSpec(Rule = Orderly)]
    public async Task on_passivating_runs_on_a_graceful_handover_before_the_slot_is_let_go()
    {
        await GivenKioskOpen(theKiosk);
        await GivenKioskSold(theKiosk, "coffee");

        // The step is over when the slot's listener has stopped, which is when the slot can start on another node
        await WhenSlotGivenUp(typeof(Kiosk), theKiosk);

        ThenKioskTrailIsNow(theKiosk, "OnActivated", "sold coffee", "OnPassivating");
        ThenNotInMemory(typeof(Kiosk), theKiosk);
    }

    [BobcatSpec(Rule = BestEffort)]
    public async Task on_passivating_does_not_run_when_a_failed_message_throws_the_copy_away()
    {
        DeadLettersFailTheAct = false;
        await GivenKioskOpen(theKiosk);
        await GivenKioskSold(theKiosk, "coffee");

        // There is no price for an anchovy, so this sale fails
        await WhenReceived(new SellItem(theKiosk, "anchovy"));

        ThenDeadLettered<SellItem>();
        ThenNotInMemory(typeof(Kiosk), theKiosk);
        await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee");
    }

    [BobcatSpec(Rule = BestEffort)]
    public async Task on_passivating_does_not_run_when_the_slot_loses_its_fence()
    {
        await GivenKioskOpen(theKiosk);
        await GivenKioskSold(theKiosk, "coffee");

        WhenTheSlotLosesItsFence(theKiosk);

        ThenNotInMemory(typeof(Kiosk), theKiosk);
        await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee");
    }

    [BobcatSpec(Rule = "Completing an actor is not passivation: OnPassivating does not run for it")]
    public async Task on_passivating_does_not_run_when_the_actor_completes()
    {
        await GivenKioskOpen(theKiosk);
        await GivenKioskSold(theKiosk, "coffee");

        await WhenReceived(new CloseKiosk(theKiosk));

        ThenNotInMemory(typeof(Kiosk), theKiosk);
        await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee");
    }

    [BobcatSpec(Rule = "OnPassivating runs only for a copy that OnActivated ran for")]
    public async Task on_passivating_does_not_run_for_a_copy_that_never_handled_a_message()
    {
        await GivenKioskOpen(theKiosk);
        await GivenKioskSold(theKiosk, "coffee");
        await GivenSlotGivenUp(typeof(Kiosk), theKiosk);

        // The slot loads the kiosk as it starts. No message follows, so OnActivated never runs for that copy
        await GivenSlotHasItsNextOwner(typeof(Kiosk), theKiosk);
        ThenInMemory(typeof(Kiosk), theKiosk);

        await WhenPassivated(typeof(Kiosk), theKiosk);

        // One OnPassivating, from the handover. None for the copy the slot loaded
        await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnPassivating");
    }

    [BobcatSpec(Rule = "OnPassivating is the actor's own turn: a message that arrives while it runs waits, and then loads the actor again")]
    public async Task a_message_that_arrives_during_on_passivating_waits_and_loads_the_actor_again()
    {
        await GivenKioskOpen(theKiosk);
        await GivenKioskSold(theKiosk, "coffee");
        await GivenInTheMiddleOfPassivating(theKiosk, 10);
        await GivenArrivedDuringPassivating(new SellItem(theKiosk, "tea"));

        await WhenPassivatingIsOver(theKiosk);

        await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnPassivating", "OnActivated", "sold tea");
        await ThenKioskSold(theKiosk, "coffee, tea", 6.25m);
        ThenInMemory(typeof(Kiosk), theKiosk);
        await ThenRegisteredAs(typeof(Kiosk), theKiosk, ActorStatus.Active);
    }

    [BobcatSpec(Rule = "An OnPassivating that fails, or does not finish in time, does not keep the actor in memory")]
    public async Task an_actor_whose_on_passivating_throws_still_leaves_memory()
    {
        await GivenKioskOpen(theKiosk);
        await GivenKioskSold(theKiosk, "coffee");
        GivenPassivatingThrows(theKiosk);

        await WhenPassivated(typeof(Kiosk), theKiosk);

        await ThenKioskTrail(theKiosk, "OnActivated", "sold coffee", "OnPassivating failed");
        ThenNotInMemory(typeof(Kiosk), theKiosk);
        await ThenRegisteredAs(typeof(Kiosk), theKiosk, ActorStatus.Passivated);
    }
}

// One slot that keeps at most two kiosks in memory, and gives an OnPassivating one second
[BobcatFeature("An actor's OnPassivating method, at the limit on loaded actors and past its timeout")]
public class on_passivating_at_the_limit_and_past_its_timeout(KioskLimitSpecHost app)
    : ActorSpec(app), IClassFixture<KioskLimitSpecHost>, IAsyncLifetime
{
    private readonly Guid kioskA = Guid.NewGuid();
    private readonly Guid kioskB = Guid.NewGuid();
    private readonly Guid kioskC = Guid.NewGuid();

    // Every specification here counts the kiosks of the one slot, so each one starts with none
    public async ValueTask InitializeAsync()
    {
        await App.Host.ResetResourceState();

        var slot = mailboxSlotOf(typeof(Kiosk), kioskA);
        var listener = theRuntime.Endpoints.FindListeningAgent(slot.External.Uri)
                       ?? throw new InvalidOperationException($"No listener for the slot {slot.External.Uri}");
        await listener.StopAndDrainAsync();
        await listener.StartAsync();
        await slot.Loaded;
    }

    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatSpec(Rule = "OnPassivating runs when the actor leaves memory in an orderly way: idle passivation, an operator's passivation, the limit on loaded actors, and a graceful handover")]
    public async Task on_passivating_runs_for_an_actor_dropped_at_the_limit_on_loaded_actors()
    {
        Label(typeof(Kiosk), kioskA, "kiosk A");
        Label(typeof(Kiosk), kioskB, "kiosk B");
        Label(typeof(Kiosk), kioskC, "kiosk C");
        await GivenKiosksSoldACoffeeAMinuteApart(kioskA, kioskB);

        await WhenReceived(new OpenKiosk(kioskC));

        await ThenNoLongerInMemory(typeof(Kiosk), kioskA);
        await ThenKioskTrail(kioskA, "OnActivated", "sold coffee", "OnPassivating");
        await ThenKioskTrail(kioskB, "OnActivated", "sold coffee");
        await ThenRegisteredAs(typeof(Kiosk), kioskA, ActorStatus.Passivated);
    }

    [BobcatSpec(Rule = "An OnPassivating that fails, or does not finish in time, does not keep the actor in memory")]
    public async Task an_actor_whose_on_passivating_does_not_finish_in_time_still_leaves_memory()
    {
        await GivenKioskOpen(kioskA);
        await GivenKioskSold(kioskA, "coffee");
        GivenPassivatingNeverReturns(kioskA);

        // Its OnPassivating gets the one second this application allows it
        await WhenPassivated(typeof(Kiosk), kioskA);

        ThenNotInMemory(typeof(Kiosk), kioskA);
        await ThenRegisteredAs(typeof(Kiosk), kioskA, ActorStatus.Passivated);
        await ThenKioskTrail(kioskA, "OnActivated", "sold coffee");
    }
}
