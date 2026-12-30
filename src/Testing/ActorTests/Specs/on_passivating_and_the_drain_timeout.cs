using ActorTests.Specs.Activation;
using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Wolverine;
using Wolverine.Actors;

namespace ActorTests.Specs;

/// <summary>
///     GH-7093. The kiosks on one slot that passivates them one at a time, on a node that gives a slot one second to
///     drain. An OnPassivating gets far longer than that, so only the drain timeout can end the wait for one
/// </summary>
public class KioskDrainSpecHost : KioskSpecHost
{
    internal CapturedLog Log { get; } = new();

    protected override string Schema => "actor_specs_kiosk_drain";

    protected override int Slots => 1;

    protected override void ConfigureActors(WolverineOptions opts, ActorOptions actors)
    {
        actors.MaxConcurrentActorsPerSlot = 1;
        actors.OnPassivatingTimeout = 20.Seconds();
    }

    protected override void Configure(WolverineOptions opts)
    {
        base.Configure(opts);
        opts.Durability.DrainTimeout = 1.Seconds();
        opts.Services.AddSingleton<ILoggerProvider>(Log);
    }
}

// GH-7093. DurabilitySettings.DrainTimeout bounds the OnPassivating calls of a handover for the slot as a whole
[BobcatFeature("An actor's OnPassivating method and the drain timeout of a handover")]
public class on_passivating_and_the_drain_timeout(KioskDrainSpecHost app)
    : ActorSpec(app), IClassFixture<KioskDrainSpecHost>, IAsyncLifetime
{
    private const string Bounded =
        "On a handover, OnPassivating is called until DrainTimeout runs out for the slot, and the actors whose turn had not come leave memory without it";

    private readonly Guid kioskA = Guid.NewGuid();
    private readonly Guid kioskB = Guid.NewGuid();
    private readonly Guid kioskC = Guid.NewGuid();

    // The specifications count on what is in memory in the one slot, so each starts with an empty one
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

    [BobcatSpec(Rule = Bounded)]
    public async Task no_more_on_passivating_calls_start_once_the_drain_timeout_has_run_out()
    {
        await GivenKiosksSoldACoffeeAMinuteApart(kioskA, kioskB, kioskC);
        GivenPassivatingNeverReturns(kioskA);
        GivenPassivatingNeverReturns(kioskB);
        GivenPassivatingNeverReturns(kioskC);

        // One kiosk at a time: the first one uses the slot's whole second up
        await WhenSlotGivenUp(typeof(Kiosk), kioskA);

        ThenPassivatingWasCalledFor(1, kioskA, kioskB, kioskC);
        ThenNotInMemory(typeof(Kiosk), kioskA);
        ThenNotInMemory(typeof(Kiosk), kioskB);
        ThenNotInMemory(typeof(Kiosk), kioskC);
        ThenTheCutIsLogged(3);
    }

    [BobcatSpec(Rule = Bounded)]
    public async Task the_slots_next_owner_carries_on_with_an_actor_that_never_had_its_on_passivating()
    {
        await GivenKiosksSoldACoffeeAMinuteApart(kioskA, kioskB);
        GivenPassivatingNeverReturns(kioskA);
        GivenPassivatingNeverReturns(kioskB);
        await GivenSlotGivenUp(typeof(Kiosk), kioskA);
        await GivenSlotHasItsNextOwner(typeof(Kiosk), kioskA);

        await WhenReceived(new SellItem(kioskA, "tea"));
        await WhenReceived(new SellItem(kioskB, "tea"));

        await ThenKioskTrail(kioskA, "OnActivated", "sold coffee", "OnActivated", "sold tea");
        await ThenKioskTrail(kioskB, "OnActivated", "sold coffee", "OnActivated", "sold tea");
        await ThenKioskSold(kioskA, "coffee, tea", 6.25m);
        await ThenKioskSold(kioskB, "coffee, tea", 6.25m);
    }

    [Then("OnPassivating was called for {count} of the kiosks {kiosks}, and for none of the others")]
    public void ThenPassivatingWasCalledFor(int count, params Guid[] kiosks)
    {
        var trail = App.Host.Services.GetRequiredService<KioskTrail>();
        SpecAssert.Check("called", kiosks.Sum(trail.WaitingInPassivation), count);
    }

    [Then("a warning says the slot was given up before OnPassivating had run for all {count} actors, because the drain timeout ran out")]
    public void ThenTheCutIsLogged(int count) =>
        SpecAssert.Fact(((KioskDrainSpecHost)App).Log.Has(LogLevel.Warning, "was given up before OnPassivating had run",
            $"all {count} actor(s)", "drain timeout of 00:00:01"), "the warning is logged");
}
