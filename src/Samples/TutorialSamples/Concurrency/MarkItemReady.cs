using JasperFx;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Runtime.Handlers;

namespace TutorialSamples.Concurrency;

public record OrderCreated(string[] ItemNames);
public record ItemReady(string ItemName);

public class Order
{
    public Guid Id { get; set; }
    public int Version { get; set; }
    public HashSet<string> Waiting { get; set; } = [];

    public void Apply(OrderCreated e) => Waiting = [.. e.ItemNames];
    public void Apply(ItemReady e) => Waiting.Remove(e.ItemName);
}

#region sample_concurrency_stale_version_to_dead_letter_queue
public record MarkItemReady(Guid OrderId, string ItemName, int Version);

public static class MarkItemReadyHandler
{
    // Error handling policies for only this message handler
    public static void Configure(HandlerChain chain)
    {
        // The order has moved on, so trying again can't ever work.
        // Send the message straight to the dead letter queue,
        // or use Discard() to just throw it away
        chain.OnException<ConcurrencyException>().MoveToErrorQueue();
    }

    public static ItemReady Handle(
        MarkItemReady command,

        // Wolverine + Marten will assert that the Order stream
        // in question has not advanced from command.Version
        [WriteAggregate] Order order)
        => new(command.ItemName);
}
#endregion
