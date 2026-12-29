using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Http;
using Wolverine.Runtime;
using Wolverine.SignalR;
using Wolverine.SignalR.Internals;

namespace ActorTests.Recipes;

// GH-6958, part 1, decided 12/29: following one actor from a browser or a mobile client without polling is a recipe
// built from pieces Wolverine already has, not a feature. The actor publishes its change as a cascaded message, which is
// sent only once the actor's state was saved, to a SignalR group named for the actor; a client joins the group through a
// hub method behind the application's own check; and the progress of a long-running step reaches the client that
// started it the same way. The documentation's samples (docs/guide/durability/actors.md), run by the specifications in
// pushing_an_actors_changes_to_clients.cs

#region sample_actor_push_order

public record PlaceOrder(Guid OrderId, string CustomerId);

public record ShipOrder(Guid OrderId);

// Pushed to every client following the order
public record OrderStatusChanged(Guid OrderId, string Status) : WebSocketMessage;

[Actor("order")]
public class Order : Actor
{
    public Guid Id { get; set; }
    public string CustomerId { get; set; } = "";
    public string Status { get; set; } = "placed";

    // One SignalR group for each actor, named by the actor's identity: actor://order/{id}
    public static string GroupFor(Guid orderId) => ActorIdentity.UriFor("order", orderId).ToString();

    public static Order Start(PlaceOrder command) => new() { Id = command.OrderId, CustomerId = command.CustomerId };

    public SignalRMessage<OrderStatusChanged> Handle(ShipOrder command)
    {
        Status = "shipped";

        // Cascaded, so it is sent only once the order's new state was saved
        return new OrderStatusChanged(Id, Status).ToWebSocketGroup(GroupFor(Id));
    }
}

#endregion

#region sample_actor_push_hub

// The hub the clients connect to. It is still a WolverineHub, so messages sent over the connection reach their
// Wolverine handlers as before
[Authorize]
public class UpdatesHub(SignalRTransport endpoint, IActorRegistry registry) : WolverineHub(endpoint)
{
    // Called by the client: connection.invoke("WatchOrder", orderId)
    public async Task<OrderStatusChanged> WatchOrder(Guid orderId)
    {
        // The application's own rule: customers follow only their own orders. An order that isn't there is refused in
        // the same words, so guessing ids tells nobody anything
        var order = await registry.StateAsync<Order>(orderId);
        if (order == null || order.CustomerId != Context.UserIdentifier)
        {
            throw new HubException("You can't follow this order");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, Order.GroupFor(orderId));

        // Read again now that the connection is in the group, and answer with where the order stands. A change saved
        // between the first read and the join would otherwise be missed
        order = await registry.StateAsync<Order>(orderId);
        return new OrderStatusChanged(orderId, order?.Status ?? "gone");
    }

    public Task StopWatchingOrder(Guid orderId) =>
        Groups.RemoveFromGroupAsync(Context.ConnectionId, Order.GroupFor(orderId));

    // The same for an import: only the user who started it follows its progress
    public async Task WatchImport(Guid importId)
    {
        var import = await registry.StateAsync<CsvImport>(importId);
        if (import == null || import.StartedBy != Context.UserIdentifier)
        {
            throw new HubException("You can't follow this import");
        }

        await Groups.AddToGroupAsync(Context.ConnectionId, CsvImport.GroupFor(importId));
    }
}

#endregion

#region sample_actor_push_import

// The body of POST /imports
public record StartImport(Guid Id, int Rows);

public record StartCsvImport(Guid Id, string StartedBy, int Rows);

public record RunCsvImport(Guid Id);

// Pushed to the clients following the import
public record ImportProgressed(Guid ImportId, string State, long Processed, long? Total) : WebSocketMessage;

public static class ImportEndpoints
{
    // Answers 202 Accepted with the Location of the status endpoint Wolverine generates. The cascaded starting message
    // starts the import in its own slot
    [Authorize]
    [WolverinePost("/imports")]
    public static (AcceptedOperation<CsvImport>, StartCsvImport) Start(StartImport request, ClaimsPrincipal user) =>
        (new AcceptedOperation<CsvImport>(request.Id),
            new StartCsvImport(request.Id, user.FindFirstValue(ClaimTypes.NameIdentifier)!, request.Rows));
}

[Actor("csv-import")]
public class CsvImport : Actor
{
    public Guid Id { get; set; }
    public string StartedBy { get; set; } = "";
    public int Rows { get; set; }

    public static string GroupFor(Guid importId) => ActorIdentity.UriFor("csv-import", importId).ToString();

    public static (CsvImport, RunCsvImport) Start(StartCsvImport command) =>
        (new CsvImport { Id = command.Id, StartedBy = command.StartedBy, Rows = command.Rows }, new RunCsvImport(command.Id));

    // One long-running step. What it reports is what the clients are pushed
    public async Task Handle(RunCsvImport command, ActorStep step, IImportSource source)
    {
        var imported = 0;
        await foreach (var _ in source.ReadRowsAsync(Id, Rows, step.Cancellation))
        {
            // Import the row...
            step.Report(++imported, Rows);
        }
    }
}

#endregion

/// <summary>Where an import's rows come from. The application's own</summary>
public interface IImportSource
{
    IAsyncEnumerable<string> ReadRowsAsync(Guid importId, int rows, CancellationToken cancellation);
}

#region sample_actor_push_progress

// Registered in the container: services.AddSingleton<IActorProgressObserver, PushImportProgress>()
public class PushImportProgress(IWolverineRuntime runtime) : IActorProgressObserver
{
    public ValueTask OnProgressAsync(ActorProgress progress)
    {
        // The steps of every actor type are reported here. Only the imports are pushed
        if (!ActorIdentity.TryParse(new Uri(progress.ActorUri), out var alias, out _, out var id) || alias != "csv-import")
        {
            return ValueTask.CompletedTask;
        }

        // A message of the application's own: an ActorProgress also carries the node and the text of a failure
        var message = new ImportProgressed(Guid.Parse(id), progress.Transition.ToString(), progress.Processed, progress.Total);

        // The group is named by the actor's identity, which is what the progress carries. This isn't a handler, so
        // there is no transaction to wait for: the message is sent right away
        return new MessageBus(runtime).PublishAsync(message.ToWebSocketGroup(progress.ActorUri));
    }
}

#endregion
