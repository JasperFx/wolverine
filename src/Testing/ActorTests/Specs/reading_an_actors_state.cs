using System.Globalization;
using Bobcat;
using Bobcat.Xunit;
using Wolverine.Actors;

namespace ActorTests.Specs;

// GH-6941, tier 1. IActorRegistry.StateAsync<TActor>(): an actor's last saved state, read from its storage without going
// through its mailbox. Read-only handlers served by the owner (tier 2) wait for demand
[BobcatFeature("Reading an actor's state")]
[Collection<SharedHost<ActorSpecHost>>]
public abstract class reading_an_actors_state(ActorSpecHost app) : ActorSpec(app), IAsyncDisposable
{
    private const string TheLastSavedState =
        "An actor's last saved state can be read without going through its mailbox";

    private readonly Guid theDevice = Guid.NewGuid();
    private readonly Guid theReindex = Guid.NewGuid();

    private Device? _device;
    private Reindex? _reindex;

    // A step held in the middle of a page would otherwise go on running beside the next specification of the application
    public ValueTask DisposeAsync() => CleanUpLongRunningWorkAsync();

    [BobcatRule(TheLastSavedState)]
    public class the_last_saved_state(ActorSpecHost app) : reading_an_actors_state(app)
    {
        [BobcatSpec]
        public async Task the_saved_state_is_read_on_the_node_that_owns_the_actor()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));
            await GivenReceived(new DeviceReading(theDevice, 21.0));

            await WhenDeviceStateRead(theDevice);

            ThenTheAnswerHasTheReadings("20.5, 21");
        }

        [BobcatSpec]
        public async Task reading_an_actor_that_does_not_exist_answers_with_nothing()
        {
            await WhenDeviceStateRead(theDevice);

            ThenThereIsNoSuchDevice();
            await ThenNotRegistered(typeof(Device), theDevice);
            ThenNotInMemory(typeof(Device), theDevice);
        }
    }

    [BobcatRule("A read hands back a copy of its own that is never the actor in the slot")]
    public class a_copy_of_its_own(ActorSpecHost app) : reading_an_actors_state(app)
    {
        [BobcatSpec]
        public async Task changing_what_a_read_returned_does_not_change_the_actor()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));
            await GivenReadAndChanged(theDevice, 99.0);

            await WhenReceived(new DeviceReading(theDevice, 21.0));

            await ThenDeviceHandledReadings(theDevice, "20.5, 21");
        }

        [BobcatSpec]
        public async Task reading_a_passivated_actor_does_not_bring_it_into_memory()
        {
            await GivenReceived(new RegisterDevice(theDevice));
            await GivenReceived(new DeviceReading(theDevice, 20.5));
            await GivenPassivated(typeof(Device), theDevice);

            await WhenDeviceStateRead(theDevice);

            ThenTheAnswerHasTheReadings("20.5");
            ThenNotInMemory(typeof(Device), theDevice);
            await ThenRegisteredAs(typeof(Device), theDevice, ActorStatus.Passivated);
        }
    }

    [BobcatRule("A read of the saved state never waits behind the actor's mailbox")]
    public class never_behind_the_mailbox(ActorSpecHost app) : reading_an_actors_state(app)
    {
        [BobcatSpec]
        public async Task a_read_is_answered_while_a_long_step_runs()
        {
            await GivenReceived(new StartReindex(theReindex));
            await GivenStepRunning(theReindex, pages: 5, page: 2);

            await WhenReindexStateRead(theReindex);

            ThenStepStillRunning(typeof(Reindex), theReindex);
            ThenTheReindexIs("not finished");
        }
    }

    [BobcatRule("A read of the saved state is behind by at most the message that is running right now")]
    public class how_far_behind_a_read_is(ActorSpecHost app) : reading_an_actors_state(app)
    {
        [BobcatSpec]
        public async Task a_read_sees_a_message_once_it_has_finished()
        {
            await GivenReceived(new StartReindex(theReindex));
            await GivenStepRunning(theReindex, pages: 5, page: 2);
            await GivenReindexStateRead(theReindex);
            ThenTheReindexIs("not finished");

            await WhenStepFinishedAndReadAgain(theReindex);

            ThenTheReindexIs("finished");
        }
    }

    [BobcatRule("A registry written by the application that does not read state says so when asked to")]
    public class a_registry_that_cannot_read_state(ActorSpecHost app) : reading_an_actors_state(app)
    {
        // Decision 0.2 (12/27). StateAsync() is a default interface member, so a registry an application wrote itself, such as
        // a test fake, still compiles without it
        [BobcatSpec]
        public async Task a_hand_written_registry_refuses_to_read_state_as_not_supported()
        {
            GivenARegistryWrittenByTheApplication();

            await WhenDeviceStateReadThroughThatRegistry(theDevice);

            ThenTheReadIsRefusedAsNotSupported();
        }
    }

    [BobcatRule("A tenant's actor is read from that tenant's storage")]
    public class a_tenants_actor(ActorSpecHost app) : reading_an_actors_state(app)
    {
        // Not built yet
        [BobcatSpec(Pending = true)]
        public void the_same_id_in_two_tenants_reads_two_different_actors()
        {
            // Given tenants "red" and "blue", each with a database of its own
            // And device "sensor-42" of tenant "red" has the reading 20.5
            // And device "sensor-42" of tenant "blue" has the reading 30.0
            // When the state of device "sensor-42" of tenant "blue" is read
            // Then the answer has the reading 30.0
        }
    }

    [BobcatRule(TheLastSavedState)]
    public class the_last_saved_state_planned(ActorSpecHost app) : reading_an_actors_state(app)
    {
        [BobcatSpec(Pending = true)]
        public void the_saved_state_is_read_on_a_node_that_does_not_own_the_actor()
        {
            // Given two nodes that share the slots between them
            // And a device with the readings 20.5 and 21.0 whose slot the second node owns
            // When the device's state is read on the first node
            // Then the answer has the readings 20.5 and 21.0
            // And the device is not held in memory on the first node
        }
    }

    // ---- steps -----------------------------------------------------------------------------

    [When("the device {id}'s state is read")]
    public async Task WhenDeviceStateRead(Guid id) => _device = await theRegistry.StateAsync<Device>(id);

    [Given("the device {id}'s state was read, and the caller added the reading {value} to what it was given")]
    public async Task GivenReadAndChanged(Guid id, double value)
    {
        var copy = await theRegistry.StateAsync<Device>(id);
        copy!.Readings.Add(value);
    }

    [Given("the reindex {id}'s state was read")]
    public async Task GivenReindexStateRead(Guid id) => _reindex = await theRegistry.StateAsync<Reindex>(id);

    [When("the reindex {id}'s state is read")]
    public async Task WhenReindexStateRead(Guid id) => _reindex = await theRegistry.StateAsync<Reindex>(id);

    [When("the step of the reindex {id} runs to its end, and its state is read again")]
    public async Task WhenStepFinishedAndReadAgain(Guid id)
    {
        WhenStepRunsToItsEnd(id);
        await SpecAssert.EventuallyAsync("finished",
            async () => (await theRegistry.StateAsync<Reindex>(id))?.Finished ?? false, true, timeout: Timeout);
        _reindex = await theRegistry.StateAsync<Reindex>(id);
    }

    private IActorRegistry? _handWritten;
    private Exception? _readFailure;

    [Given("a registry written by the application, which implements only the members it must")]
    public void GivenARegistryWrittenByTheApplication() => _handWritten = new HandWrittenRegistry();

    [When("the device {id}'s state is read through that registry")]
    public async Task WhenDeviceStateReadThroughThatRegistry(Guid id)
    {
        try
        {
            _device = await _handWritten!.StateAsync<Device>(id);
        }
        catch (Exception e)
        {
            _readFailure = e;
        }
    }

    [Then("the read is refused with a NotSupportedException")]
    public void ThenTheReadIsRefusedAsNotSupported() =>
        SpecAssert.Check("refused with", _readFailure?.GetType().Name ?? "no exception", nameof(NotSupportedException));

    [Then("the answer has the readings {readings}")]
    public void ThenTheAnswerHasTheReadings(string readings) =>
        SpecAssert.Check("readings",
            _device == null ? "no device" : string.Join(", ", _device.Readings.Select(x => x.ToString(CultureInfo.InvariantCulture))),
            readings);

    [Then("the answer is that there is no such device")]
    public void ThenThereIsNoSuchDevice() => SpecAssert.Fact(_device == null, "there is no such device");

    [Then("the answer says the reindex is {state}")]
    public void ThenTheReindexIs(string state) =>
        SpecAssert.Check("the reindex is", _reindex == null ? "no reindex" : _reindex.Finished ? "finished" : "not finished", state);
}

/// <summary>
///     Decision 0.2. A registry an application could write itself, a test fake for instance: only the members of
///     <see cref="IActorRegistry" /> that have no default
/// </summary>
internal sealed class HandWrittenRegistry : IActorRegistry
{
    public Task<Uri> StartAsync(object startMessage, Wolverine.DeliveryOptions? options = null, CancellationToken token = default) =>
        throw new NotImplementedException();

    public Task<ActorSnapshot?> FindAsync(Uri actor, CancellationToken token = default) => Task.FromResult<ActorSnapshot?>(null);

    public Task<ActorPage> QueryAsync(ActorQuery query, CancellationToken token = default) => throw new NotImplementedException();

    public Task<ActorControlResult> StopAsync(Uri actor, CancellationToken token = default) => throw new NotImplementedException();

    public Task<ActorControlResult> PassivateAsync(Uri actor, CancellationToken token = default) =>
        throw new NotImplementedException();

    public Task<int> PurgeTenantAsync(string tenantId, CancellationToken token = default) => Task.FromResult(0);

    public Task<IReadOnlyList<ActorReminder>> RemindersAsync(Uri actor, CancellationToken token = default) =>
        Task.FromResult<IReadOnlyList<ActorReminder>>([]);

    public Task<ActorControlResult> CancelStepAsync(Uri actor, CancellationToken token = default) =>
        throw new NotImplementedException();

    public ActorProgress? ProgressOf(Uri actor) => null;
}
