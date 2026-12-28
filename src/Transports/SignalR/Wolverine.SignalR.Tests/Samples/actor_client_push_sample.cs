using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;

namespace Wolverine.SignalR.Tests.Samples;

// GH-6958, decided 12/27: pushing an actor's changes to browser clients is a recipe, not a feature. The actor publishes
// its change as a cascaded message, which goes through the outbox like any other and so is only sent once the actor's
// state was saved, and Wolverine's SignalR transport delivers it to a SignalR group named for the actor. Compiled here so
// the documentation's sample keeps building; not run as a test

#region sample_actor_client_push_messages

// Sent by a browser over SignalR to follow one order
public record WatchOrder(Guid OrderId) : WebSocketMessage;

// Pushed to every browser following the order
public record OrderStatusChanged(Guid OrderId, string Status) : WebSocketMessage;

public record ShipOrder([property: SagaIdentity] Guid OrderId);

#endregion

#region sample_actor_client_push

[WolverineIgnore] // Only the documentation's sample: keeps this test assembly's own discovery away from it
[Actor("watched-order")]
public class WatchedOrder : Actor
{
    public Guid Id { get; set; }
    public string Status { get; set; } = "placed";

    public static string GroupFor(Guid orderId) => $"order:{orderId}";

    public SignalRMessage<OrderStatusChanged> Handle(ShipOrder command)
    {
        Status = "shipped";

        // Cascaded, so it goes out only if the order's new state was saved
        return new OrderStatusChanged(Id, Status).ToWebSocketGroup(GroupFor(Id));
    }
}

[WolverineIgnore]
public static class WatchOrderHandler
{
    // Received from the browser's own SignalR connection, which joins the order's group. Check that the user may see
    // the order before letting the connection in: nobody should follow an actor by guessing its id
    public static AddConnectionToGroup Handle(WatchOrder command) => new(WatchedOrder.GroupFor(command.OrderId));
}

#endregion
