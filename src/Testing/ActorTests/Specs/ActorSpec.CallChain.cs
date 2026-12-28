using Bobcat;
using JasperFx.Core;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Transports;

namespace ActorTests.Specs;

// Actors wave 2. The steps about the call chain header (ActorCallChain) that the ask through an actor's mailbox
// (GH-6939) and request-then-continue (GH-6940) share
public abstract partial class ActorSpec
{
    [When("a call to the switchboard {id} is sent through its slot's own queue, carrying the call chain {chain}")]
    public async Task WhenCallSentThroughTheSlotQueue(Guid id, string chain)
    {
        var identity = UriOf(typeof(Switchboard), id).ToString();
        var slot = mailboxSlotOf(typeof(Switchboard), id);

        // Straight to the slot's endpoint on its transport, past the shortcut a node takes to a slot it owns, so the
        // envelope makes the whole trip through the broker or the database queue
        var options = new DeliveryOptions { GroupId = identity };
        options.Headers[EnvelopeConstants.ActorIdKey] = identity;
        options.Headers[ActorCallChain.HeaderName] = chain;

        // The slot's listener starts after the application does, and may empty its queue as it starts (AutoPurgeOnStartup),
        // so a message sent before it owns the slot could be lost to the purge
        await SpecAssert.EventuallyAsync("the slot's listener", () =>
                slot.IsOwned && theRuntime.Endpoints.FindListeningAgent(slot.External.Uri)?.Status == ListeningStatus.Accepting,
            true, timeout: 60.Seconds());

        // Not a tracked session: a slot on a polled transport, a database queue or a Redis stream, can take long under load,
        // so the next step waits for what the switchboard saw instead
        await App.Host.MessageBus().EndpointFor(slot.External.Uri).SendAsync(new PutCallThrough(id), options);
    }

    [Then("the switchboard {id} saw the call chains {chains}")]
    public async Task ThenTheSwitchboardSawTheCallChains(Guid id, string chains)
    {
        await SpecAssert.EventuallyAsync("call chains",
            async () => string.Join(" | ", (await theRegistry.StateAsync<Switchboard>(id))?.CallChains ?? []),
            chains, timeout: 60.Seconds());
    }
}
