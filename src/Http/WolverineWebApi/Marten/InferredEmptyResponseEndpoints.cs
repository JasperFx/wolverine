using System.Collections.Concurrent;
using Wolverine;
using Wolverine.Http;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Persistence.EventSourcing;

namespace WolverineWebApi.Marten;

// GH-6647. Endpoints whose first (or only) return value is one of Wolverine's non-body types, with no
// [EmptyResponse] anywhere: each one answers 204 No Content exactly as if it had been marked [EmptyResponse]

public record MarkItemsReadyInferred(Guid OrderId, string[] ItemNames);
public record MarkItemsReadyWithMartenEvents(Guid OrderId, string[] ItemNames);
public record MarkItemsReadyAndNotify(Guid OrderId, string[] ItemNames);
public record MarkItemsReadyExplicitly(Guid OrderId, string[] ItemNames);
public record MarkItemsReadyWithBody(Guid OrderId, string[] ItemNames);

public record SendInferredOutgoing(string Name);
public record RunInferredSideEffect(string Name);
public record InsertInferredEmptyDoc(Guid Id, string Name);
public record StoreInferredEmptyDoc(Guid Id, string Name);

public class InferredEmptyDoc
{
    public Guid Id { get; set; }
    public string Name { get; set; } = null!;
}

public record RecordingSideEffect(string Name) : ISideEffect
{
    public static readonly ConcurrentBag<string> Executed = new();

    public void Execute() => Executed.Add(Name);
}

#region sample_inferred_empty_response
public static class InferredEmptyResponseEndpoints
{
    // No [EmptyResponse] needed: EventsToAppend is never a response body, so this endpoint
    // appends the events to the Order stream and answers 204 No Content
    [WolverinePost("/empty-inferred/events-to-append")]
    public static EventsToAppend MarkReady(MarkItemsReadyInferred command, [WriteAggregate] Order order)
    {
        var events = new EventsToAppend();
        foreach (var name in command.ItemNames) events.Add(new ItemReady(name));

        return events;
    }

    // Same for OutgoingMessages: the messages are cascaded, and the endpoint answers 204
    [WolverinePost("/empty-inferred/outgoing")]
    public static OutgoingMessages Send(SendInferredOutgoing command)
    {
        return [new HttpMessage1(command.Name)];
    }

    // ...and for any storage action or other side effect
    [WolverinePost("/empty-inferred/storage-action")]
    public static IStorageAction<InferredEmptyDoc> Insert(InsertInferredEmptyDoc command)
    {
        return Storage.Insert(new InferredEmptyDoc { Id = command.Id, Name = command.Name });
    }
}
#endregion

public static class MoreInferredEmptyResponseEndpoints
{
    [WolverinePost("/empty-inferred/marten-events")]
    public static Events MarkReady(MarkItemsReadyWithMartenEvents command, [WriteAggregate] Order order)
    {
        var events = new Events();
        foreach (var name in command.ItemNames) events.Add(new ItemReady(name));

        return events;
    }

    // The FIRST return value decides: a non-body type first means no body at all
    [WolverinePost("/empty-inferred/events-and-messages")]
    public static (EventsToAppend, OutgoingMessages) MarkReadyAndNotify(MarkItemsReadyAndNotify command,
        [WriteAggregate] Order order)
    {
        var events = new EventsToAppend();
        foreach (var name in command.ItemNames) events.Add(new ItemReady(name));

        return (events, [new HttpMessage1("ready")]);
    }

    [WolverinePost("/empty-inferred/side-effect")]
    public static RecordingSideEffect Run(RunInferredSideEffect command)
    {
        return new RecordingSideEffect(command.Name);
    }

    [WolverinePost("/empty-inferred/marten-op")]
    public static StoreDoc<InferredEmptyDoc> Store(StoreInferredEmptyDoc command)
    {
        return MartenOps.Store(new InferredEmptyDoc { Id = command.Id, Name = command.Name });
    }

    // [EmptyResponse] keeps working, and is now simply redundant on an endpoint like this one
    [WolverinePost("/empty-inferred/explicit"), EmptyResponse]
    public static EventsToAppend MarkReadyExplicitly(MarkItemsReadyExplicitly command, [WriteAggregate] Order order)
    {
        var events = new EventsToAppend();
        foreach (var name in command.ItemNames) events.Add(new ItemReady(name));

        return events;
    }

    // An ordinary type first is still the response body, and the events after it are still appended
    [WolverinePost("/empty-inferred/body-first")]
    public static (OrderStatus, Events) MarkReadyWithBody(MarkItemsReadyWithBody command, [WriteAggregate] Order order)
    {
        var events = new Events();
        foreach (var name in command.ItemNames) events.Add(new ItemReady(name));

        return (new OrderStatus(command.OrderId, false), events);
    }
}
