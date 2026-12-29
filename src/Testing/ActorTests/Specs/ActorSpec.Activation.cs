using System.Globalization;
using ActorTests.Specs.Activation;
using Bobcat;
using Bobcat.Engine;
using Microsoft.Extensions.DependencyInjection;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Tracking;

namespace ActorTests.Specs;

// GH-6957. The steps about an actor's OnActivated and OnPassivating methods. The kiosk reads its price list when it
// comes into memory, and its lifecycle methods and handlers write down what they did on a trail, in order
public abstract partial class ActorSpec
{
    private KioskTrail theKioskTrail => App.Host.Services.GetRequiredService<KioskTrail>();

    private Task? _passivationUnderWay;

    // ---- arrange ---------------------------------------------------------------------------

    [Given("the kiosk {id} is open")]
    public Task GivenKioskOpen(Guid id) => GivenReceived(new OpenKiosk(id));

    [Given("the kiosk {id} has sold a {item}")]
    public Task GivenKioskSold(Guid id, string item) => GivenReceived(new SellItem(id, item));

    [Given("the price list cannot be read the next {times} time(s) the kiosk {id} is activated")]
    public void GivenThePriceListCannotBeRead(int times, Guid id) => theKioskTrail.PriceListCannotBeRead(id, times);

    [Given("the kiosk {id}'s OnActivated takes {milliseconds} ms to read the price list")]
    public void GivenSlowActivation(Guid id, int milliseconds) => theKioskTrail.PriceListIsSlow(id, milliseconds);

    [Given("the kiosk {id}'s OnActivated also counts a restock, in a member that is saved")]
    public void GivenActivationChangesSavedState(Guid id) => theKioskTrail.RestockOnActivation(id);

    [Given("the kiosk {id}'s OnPassivating throws")]
    public void GivenPassivatingThrows(Guid id) => theKioskTrail.FailPassivations(id);

    [Given("the kiosk {id}'s OnPassivating never returns")]
    public void GivenPassivatingNeverReturns(Guid id)
    {
        theKioskTrail.HoldPassivations(id);
        _longRunningCleanUp.Add(() =>
        {
            theKioskTrail.ReleasePassivation(id);
            return Task.CompletedTask;
        });
    }

    [Given("the kiosk {id} has sat idle for {minutes} minutes, and its slot's look for idle actors is in the middle of the kiosk's OnPassivating")]
    public async Task GivenInTheMiddleOfPassivating(Guid id, int minutes)
    {
        theKioskTrail.HoldPassivations(id);
        _longRunningCleanUp.Add(async () =>
        {
            theKioskTrail.ReleasePassivation(id);
            if (_passivationUnderWay != null) await _passivationUnderWay.WaitAsync(LongRunningSettles);
        });

        letTimePass(TimeSpan.FromMinutes(minutes));
        _passivationUnderWay = Task.Run(slotsLookForIdleActorsAsync);

        await SpecAssert.EventuallyAsync("OnPassivating is running", () => theKioskTrail.WaitingInPassivation(id), 1,
            timeout: Timeout);
    }

    [Given("{message} has arrived meanwhile, and waits in its kiosk's mailbox")]
    public async Task GivenArrivedDuringPassivating(SellItem message)
    {
        await App.Host.MessageBus().SendAsync(message);
        await SpecAssert.EventuallyAsync("waiting in the mailbox", () => mailboxDepthOf(typeof(Kiosk), message.KioskId), 1,
            timeout: Timeout);
    }

    [Given("the kiosks {kiosks} have each sold a coffee, a minute apart")]
    public async Task GivenKiosksSoldACoffeeAMinuteApart(params Guid[] kiosks)
    {
        foreach (var kiosk in kiosks)
        {
            await GivenReceived(new OpenKiosk(kiosk));
            await GivenReceived(new SellItem(kiosk, "coffee"));
            letTimePass(TimeSpan.FromMinutes(1));
        }
    }

    // ---- act -------------------------------------------------------------------------------

    [When("{first} and {second} are sent to the kiosk, one after the other")]
    public Task WhenSentOneAfterAnother(SellItem first, SellItem second) =>
        App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async bus =>
        {
            await bus.SendAsync(first);
            await bus.SendAsync(second);
        }));

    [When("the kiosk {id}'s OnPassivating is over")]
    public async Task WhenPassivatingIsOver(Guid id)
    {
        await App.Host.TrackActivity().Timeout(Timeout).ExecuteAndWaitAsync((Func<IMessageContext, Task>)(async _ =>
        {
            theKioskTrail.ReleasePassivation(id);
            if (_passivationUnderWay != null) await _passivationUnderWay.WaitAsync(LongRunningSettles);
        }));
    }

    [When("the kiosk {id}'s slot loses the database lock that fences its owner")]
    public void WhenTheSlotLosesItsFence(Guid id)
    {
        var slot = mailboxSlotOf(typeof(Kiosk), id);
        slot.FenceLost();
        _longRunningCleanUp.Add(() =>
        {
            slot.FenceRegained();
            return Task.CompletedTask;
        });
    }

    // ---- assert ----------------------------------------------------------------------------

    [Then("the kiosk {id}'s lifecycle methods and handlers ran in this order: {trail}")]
    public Task ThenKioskTrail(Guid id, params string[] trail) =>
        SpecAssert.EventuallyAsync("trail", () => string.Join(", ", theKioskTrail.Of(id)), string.Join(", ", trail),
            timeout: Timeout);

    // Read once, not waited for: what has run by the time the step before this one was over
    [Then("the kiosk {id}'s lifecycle methods and handlers have already run in this order: {trail}")]
    public void ThenKioskTrailIsNow(Guid id, params string[] trail) =>
        SpecAssert.Check("trail", string.Join(", ", theKioskTrail.Of(id)), string.Join(", ", trail));

    [Then("nothing has run on the kiosk {id} since it was opened: Start created it, and OnActivated waits for its next message")]
    public void ThenNothingRanSinceTheKioskOpened(Guid id) =>
        SpecAssert.Check("trail", string.Join(", ", theKioskTrail.Of(id)), "");

    [Then("the kiosk {id} has stored the sales {items}, and takings of {takings}")]
    public async Task ThenKioskSold(Guid id, string items, decimal takings)
    {
        var kiosk = await storedActorStateAsync<Kiosk>(id);
        SpecAssert.Fact(kiosk != null, "the kiosk is stored");
        if (kiosk == null) return;

        SpecAssert.Check("sold", string.Join(", ", kiosk.Sold), items);
        SpecAssert.Check("takings", kiosk.Takings.ToString("0.00", CultureInfo.InvariantCulture),
            takings.ToString("0.00", CultureInfo.InvariantCulture));
    }

    [Then("the kiosk {id} has stored {restocks} restock(s)")]
    public async Task ThenKioskRestocks(Guid id, int restocks)
    {
        var kiosk = await storedActorStateAsync<Kiosk>(id);
        SpecAssert.Check("restocks", kiosk?.Restocks ?? -1, restocks);
    }
}
