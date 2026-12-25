using Bobcat;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Transports;

namespace ActorTests.Specs;

// The steps about the database lock that fences the owner of a database queue slot
public abstract partial class ActorSpec
{
    [Then("this node owns {count} slots, and the database fence of each slot's listener is {status}")]
    public async Task ThenSlotsOwnedWithFence(int count, ListenerFenceStatus status)
    {
        var owned = theRuntime.ActorRuntime()!.AllSlots().Where(x => x.IsOwned).ToArray();
        SpecAssert.Check("slots owned", owned.Length, count);

        foreach (var slot in owned)
        {
            // A fenced listener takes its lock as it starts polling
            await SpecAssert.EventuallyAsync($"fence of {slot.External.Uri}",
                () => theRuntime.Endpoints.FindListeningAgent(slot.External.Uri)?.FenceStatus.ToString() ?? "(no listener)",
                status.ToString(), timeout: Timeout);
        }
    }
}
