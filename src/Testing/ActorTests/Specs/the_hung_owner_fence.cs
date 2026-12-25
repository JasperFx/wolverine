using Bobcat;
using Bobcat.Xunit;
using Wolverine;
using Wolverine.Bobcat;
using Wolverine.Transports;

namespace ActorTests.Specs;

/// <summary>The application of <see cref="ActorSpecHost" />, with the database queue fence turned on</summary>
public class FencedSpecHost : ActorSpecHost
{
    protected override string Schema => "actor_specs_fenced";

    protected override void Configure(WolverineOptions opts) =>
        opts.Durability.FenceExclusiveDatabaseQueueListeners = true;
}

// The slots of these applications are PostgreSQL queues. The fence is a lock the database holds for a slot's owner,
// so a node that is hung, or cut off from the rest, cannot go on reading a slot that was given to another node
[BobcatFeature("The hung-owner fence of a database queue slot")]
public class the_hung_owner_fence_is_off_by_default(ActorSpecHost app) : ActorSpec(app), IClassFixture<ActorSpecHost>
{
    [BobcatSpec(Rule = "By default no database lock fences the owner of a slot")]
    public async Task by_default_a_slots_owner_holds_no_database_lock()
    {
        await ThenSlotsOwnedWithFence(2, ListenerFenceStatus.NotFenced);
    }
}

[BobcatFeature("The hung-owner fence of a database queue slot")]
public class the_hung_owner_fence(FencedSpecHost app) : ActorSpec(app), IClassFixture<FencedSpecHost>
{
    private readonly Guid theDevice = Guid.NewGuid();

    [BobcatSpec(Rule = "With FenceExclusiveDatabaseQueueListeners on, the owner of a slot holds the slot's database lock")]
    public async Task with_the_fence_on_a_slots_owner_holds_its_database_lock()
    {
        await ThenSlotsOwnedWithFence(2, ListenerFenceStatus.Held);
    }

    [BobcatSpec(Rule = "An actor handles its messages with the fence on")]
    public async Task actors_handle_their_messages_with_the_fence_on()
    {
        await GivenReceived(new RegisterDevice(theDevice));

        await WhenReceived(new DeviceReading(theDevice, 20.5));

        await ThenDeviceReadings(theDevice, "20.5");
        await ThenSlotsOwnedWithFence(2, ListenerFenceStatus.Held);
    }
}
