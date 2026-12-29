using System.Diagnostics;
using Bobcat;
using Wolverine;

namespace ActorTests.Specs;

// GH-6986. The steps about stopping the listener of an actor's slot, the way a node that leaves stops it
public abstract partial class ActorSpec
{
    private TimeSpan _slotListenerStopTook;

    [When("the listener of the device {id}'s slot is stopped, and started again")]
    public Task WhenTheSlotListenerStopsAndStarts(Guid id) => restartTheSlotListenerAsync(id);

    // GH-7069. Not a step, so a fixture's InitializeAsync can restart the listener before the specification starts
    // (Bobcat 1.6's BOBCAT048 refuses a step called from there)
    private protected async Task restartTheSlotListenerAsync(Guid id)
    {
        var slot = mailboxSlotOf(typeof(Device), id);
        var agent = theRuntime.Endpoints.FindListeningAgent(slot.External.Uri)
                    ?? throw new InvalidOperationException($"No listener for the slot {slot.External.Uri}");

        var stopwatch = Stopwatch.StartNew();
        await agent.StopAndDrainAsync();
        _slotListenerStopTook = stopwatch.Elapsed;

        await agent.StartAsync();
    }

    [Then("the listener stopped within {time}")]
    public void ThenTheSlotListenerStoppedWithin(string time)
    {
        var limit = Elapsed.Parse(time);
        var actual = _slotListenerStopTook <= limit
            ? $"within {time}"
            : $"after {_slotListenerStopTook.TotalSeconds:F1} seconds";

        SpecAssert.Check("stopped", actual, $"within {time}");
    }
}
