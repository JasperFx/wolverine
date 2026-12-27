using Bobcat;
using JasperFx.Core;
using Wolverine;
using Wolverine.Transports;

namespace ActorTests.Specs;

// GH-6950. The steps about one actor that receives faster than it handles, and the back pressure of its slot
public abstract partial class ActorSpec
{
    private ListeningStatus listenerStatusOfSlotOf(Guid gauge)
    {
        var slot = mailboxSlotOf(typeof(Gauge), gauge);
        return theRuntime.Endpoints.FindListeningAgent(slot.External.Uri)?.Status ?? ListeningStatus.Unknown;
    }

    [When("{count} RecordPressure messages, of {first} upwards, are sent to the gauge {id}, and nobody waits for them")]
    public async Task WhenManyPressuresAreSent(int count, double first, Guid id)
    {
        var bus = App.Host.MessageBus();
        for (var i = 0; i < count; i++)
        {
            await bus.SendAsync(new RecordPressure(id, first + i));
        }
    }

    [When("{message} is sent, nobody waits for it, and {time} passes")]
    public async Task WhenSentAndTimePasses(object message, string time)
    {
        await App.Host.MessageBus().SendAsync(message);

        // Nothing is meant to happen in the meantime, so this waits a fixed time and no longer
        await Task.Delay(Elapsed.Parse(time));
    }

    [When("the gauge {id}'s RecordPressureSlowly is let through")]
    public void WhenTheValveOpens(Guid id) => Valve.Open(id);

    [Then("the listener of the gauge {id}'s slot reports {status}")]
    public async Task ThenSlotListenerIs(Guid id, ListeningStatus status) =>
        await SpecAssert.EventuallyAsync("listener", () => listenerStatusOfSlotOf(id).ToString(), status.ToString(),
            timeout: Timeout);

    [Then("the gauge {id} has stored no pressures")]
    public async Task ThenNoPressures(Guid id) => SpecAssert.Check("pressures", await pressuresOfAsync(id), "");
}
