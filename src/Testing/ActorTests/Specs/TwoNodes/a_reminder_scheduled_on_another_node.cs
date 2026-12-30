using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using Wolverine.Tracking;

namespace ActorTests.Specs.TwoNodes;

// GH-7109. InvokeAsync() runs an actor's message where it was called. The reminder it schedules is stored, but the node that
// owns the actor's slot, and fires its reminders, was not told. The nodes judge each other's health on the application's
// clock, so node two has to be gone before the clock moves; that does not start node one's own slot again
[BobcatFeature("A reminder scheduled with InvokeAsync() on another node")]
[BobcatRule("A reminder scheduled by an actor message that was run with InvokeAsync() on a node that does not own the actor fires on the node that does")]
public class a_reminder_scheduled_on_another_node : TwoNodeActorSpec, IClassFixture<TwoNodeSpecHost>
{
    private readonly Guid theBeacon;

    public a_reminder_scheduled_on_another_node(TwoNodeSpecHost app) : base(app)
    {
        theBeacon = IdOfABeaconOwnedBy("one");
    }

    [BobcatSpec]
    public async Task the_owner_finds_it_within_a_minute()
    {
        GivenOwnedBy("one", theBeacon);
        await GivenSentFrom(new LightBeacon(theBeacon), "one");
        await GivenInvokedOn(new DimLater(theBeacon), "two");
        await GivenNodeStopped("two", "one");
        await GivenRemindersReadAgain("1 minute", "one");

        await WhenTimePassesOn("15 minutes", "one");

        await ThenDimmedOn(theBeacon, "one");
    }

    [Given("{message} has been invoked on node {node}")]
    public Task GivenInvokedOn(object message, string node) => WhenInvokedOn(message, node);

    // Each slot asks whether it is time to at every poll, and it polls all the time
    [Given("{time} has passed, and node {node} has read the reminders of its slots again")]
    public async Task GivenRemindersReadAgain(string time, string node)
    {
        var slots = TwoNodeSpecHost.SlotsOwnedBy(App.Node(node));
        foreach (var slot in slots) await slot.Ownership!.ReloadRemindersIfDueAsync(CancellationToken.None);

        BobcatClock.Controllable().Advance(Elapsed.Parse(time));

        foreach (var slot in slots)
        {
            SpecAssert.Check("read again", await slot.Ownership!.ReloadRemindersIfDueAsync(CancellationToken.None), true);
        }
    }
}
