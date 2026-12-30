using Bobcat;
using JasperFx.Core;
using Wolverine;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Transports;

namespace ActorTests.Specs;

/// <summary>An application whose inbox a specification can take away and bring back</summary>
public interface ITakesTheInboxAway
{
    Task TakeInboxAwayAsync();
    Task BringInboxBackAsync();
}

// GH-7102. The steps about a slot whose messages cannot be written to the inbox
public abstract partial class ActorSpec
{
    // The listener is stopped first, and after the outage the first probe of the database can be seconds away
    private static readonly TimeSpan SlotOutageSettles = 30.Seconds();

    private ITakesTheInboxAway theInbox => (ITakesTheInboxAway)App;

    [Given("the database is unavailable for writes to the inbox")]
    public Task GivenTheInboxIsUnavailable() => theInbox.TakeInboxAwayAsync();

    [When("the database is available again")]
    public Task WhenTheInboxIsAvailableAgain() => theInbox.BringInboxBackAsync();

    [When("{count} readings, of {first} upwards, are sent to the device {id} through its slot's queue")]
    public async Task WhenReadingsSentThroughTheSlotQueue(int count, double first, Guid id)
    {
        var slot = mailboxSlotOf(typeof(Device), id);

        // The listener may empty its queue as it starts, so nothing is sent before it listens
        await SpecAssert.EventuallyAsync("the slot's listener",
            () => theRuntime.Endpoints.FindListeningAgent(slot.External.Uri)?.Status, ListeningStatus.Accepting,
            timeout: SlotOutageSettles);

        // As a node that does not own the slot sends them. The owner's own messages skip the queue
        var identity = UriOf(typeof(Device), id).ToString();
        var endpoint = App.Host.MessageBus().EndpointFor(slot.External.Uri);
        for (var i = 0; i < count; i++)
        {
            var options = new DeliveryOptions { GroupId = identity };
            options.Headers[EnvelopeConstants.ActorIdKey] = identity;
            await endpoint.SendAsync(new DeviceReading(id, first + i), options);
        }
    }

    [Then("the listener of the device {id}'s slot reports {status}")]
    public Task ThenTheSlotOfTheDeviceReports(Guid id, ListeningStatus status)
    {
        var slot = mailboxSlotOf(typeof(Device), id).External.Uri;
        return SpecAssert.EventuallyAsync("listener",
            () => (theRuntime.Endpoints.FindListeningAgent(slot)?.Status ?? ListeningStatus.Unknown).ToString(),
            status.ToString(), timeout: SlotOutageSettles);
    }

    [Then("{count} message(s) wait in the queue of the device {id}'s slot")]
    public Task ThenWaitingInTheSlotQueue(int count, Guid id)
    {
        var queue = (RabbitMqQueue)mailboxSlotOf(typeof(Device), id).External;
        return SpecAssert.EventuallyAsync("waiting in the slot's queue", async () => (int)await queue.QueuedCountAsync(), count,
            timeout: SlotOutageSettles);
    }
}
