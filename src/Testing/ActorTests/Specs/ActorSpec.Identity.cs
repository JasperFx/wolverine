using ActorTests.Specs.Faults;
using Bobcat;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime;

namespace ActorTests.Specs;

// The steps about an actor's identity, where its messages are placed, and the faults it is told about
public abstract partial class ActorSpec
{
    private Exception? _sendRefusal;
    private bool _sentWithGroupId;

    // ---- act -------------------------------------------------------------------------------

    [When("{message} is sent with the group id {groupId}")]
    public async Task WhenSentWithGroupId(object message, string groupId)
    {
        _sentWithGroupId = true;
        _sendRefusal = null;

        try
        {
            await App.Host.MessageBus().SendAsync(message, new DeliveryOptions { GroupId = groupId });
        }
        catch (Exception e)
        {
            // The refusal is what the specification is about, so the next step judges it
            _sendRefusal = e;
        }
    }

    // ---- assert ----------------------------------------------------------------------------

    [Then("the {actorType} {id} has the identity actor://{alias}/{id}")]
    public async Task ThenIdentityIs(Type actorType, string alias, Guid id)
    {
        var expected = $"actor://{alias}/{id}";
        SpecAssert.Check("identity", UriOf(actorType, id).ToString(), expected);

        var snapshot = await theRegistry.FindAsync(new Uri(expected));
        SpecAssert.Fact(snapshot != null, $"the registry has an actor under {expected}");
    }

    [Then("the {messageType} was placed by the group id actor://{alias}/{id}")]
    public void ThenPlacedByIdentity(Type messageType, string alias, Guid id)
    {
        var sent = LastAct.Session?.Sent.RecordsInOrder().Select(x => x.Envelope)
            .Where(x => x?.Message != null && messageType.IsInstanceOfType(x.Message)).OfType<Envelope>().ToList() ?? [];

        SpecAssert.Fact(sent.Count > 0, $"a {messageType.Name} was sent by the act");
        if (sent.Count > 0) SpecAssert.Check("group id", sent[0].GroupId ?? "(none)", $"actor://{alias}/{id}");
    }

    [Then("the message is refused with an InvalidActorException that says: {reason}")]
    public void ThenSendRefused(string reason)
    {
        SpecAssert.Fact(_sentWithGroupId, "a message was sent with a group id of its own");
        SpecAssert.Fact(_sendRefusal != null, "sending the message was refused");
        if (_sendRefusal == null) return;

        SpecAssert.Check("exception", _sendRefusal.GetType().Name, nameof(InvalidActorException));
        SpecAssert.Fact(_sendRefusal.Message.Contains(reason, StringComparison.Ordinal),
            $"the refusal says \"{reason}\". It said: {_sendRefusal.Message}");
    }

    [Then("the booking {id} was told {times} time(s) that reserving seat {seat} failed")]
    public async Task ThenBookingWasToldOfTheFault(Guid id, int times, string seat)
    {
        // The fault reaches the booking through its own mailbox, after the dead letter
        await SpecAssert.EventuallyAsync("times told", async () => (await storedBookingAsync(id))?.TimesTold ?? 0, times,
            timeout: Timeout);

        var booking = await storedBookingAsync(id);
        SpecAssert.Check("seat that failed", booking?.SeatThatFailed ?? "(none)", seat);
    }

    [Then("the booking {id} has not been told of any failure")]
    public async Task ThenBookingWasNotTold(Guid id)
    {
        var booking = await storedBookingAsync(id);
        SpecAssert.Fact(booking != null, "the booking is stored");
        SpecAssert.Check("times told", booking?.TimesTold ?? 0, 0);
    }

    // A booking is kept in the lightweight saga table, like every actor of ActorSpecHost
    private async Task<Booking?> storedBookingAsync(Guid id)
    {
        var storage = await SagaSupport<Guid, Booking>.EnrollAndFetchSagaStorage(new MessageContext(theRuntime));
        await using (storage.ConfigureAwait(false))
        {
            return await storage.LoadAsync(id, CancellationToken.None);
        }
    }
}
