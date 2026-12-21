using JasperFx;
using JasperFx.Core;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.RabbitMQ;

namespace TutorialSamples.Concurrency;

public static class ConcurrencyConfiguration
{
    public static void RetryConcurrencyFailures(WolverineOptions opts)
    {
        #region sample_simple_retries_on_concurrency_exception
        opts
            // On optimistic concurrency failures from Marten
            .OnException<ConcurrencyException>()
            .RetryWithCooldown(100.Milliseconds(), 250.Milliseconds(), 500.Milliseconds())
            .Then.MoveToErrorQueue();
        #endregion
    }

    public static void PartitionByOrder(WolverineOptions opts)
    {
        #region sample_concurrency_partition_by_order
        // Four local queues. Every message for one order goes to the same queue,
        // and each queue handles one message at a time
        opts.MessagePartitioning.PublishToPartitionedLocalMessaging("orders", 4, topology =>
        {
            topology.Message<ShipItem>();
            topology.GroupBy<ShipItem>(x => x.OrderId.ToString());
        });
        #endregion
    }

    public static void StrictOrdering(WolverineOptions opts)
    {
        #region sample_using_strict_ordering_for_control_queue
        opts.UseRabbitMq().AutoProvision();

        // Wolverine will *only* listen to this queue
        // on one single node and process messages in strict
        // order
        opts.ListenToRabbitQueue("control").ListenWithStrictOrdering();

        opts.Publish(x =>
        {
            // Just keying off a made up marker interface
            x.MessagesImplementing<IControlMessage>();
            x.ToRabbitQueue("control");
        });
        #endregion
    }
}

public interface IControlMessage;

public record StartImport(int Number) : IControlMessage;

public static class StartImportHandler
{
    public static readonly List<int> Handled = [];

    public static void Handle(StartImport message) => Handled.Add(message.Number);
}

#region sample_concurrency_exclusive_lock
public record PackItem(Guid OrderId, string ItemName);

public static class PackItemHandler
{
    public static ItemReady Handle(
        PackItem command,

        // Lock the stream until the transaction is finished
        [WriteAggregate(LoadStyle = ConcurrencyStyle.Exclusive)] Order order)
        => new(command.ItemName);
}
#endregion

// No version, no lock, and no retries. Safe only because of PartitionByOrder() above
public record ShipItem(Guid OrderId, string ItemName);

public static class ShipItemHandler
{
    public static ItemReady Handle(ShipItem command, [WriteAggregate] Order order) => new(command.ItemName);
}

// Throws a ConcurrencyException the first two times
public record FlakyUpdate(Guid Id);

public static class FlakyUpdateHandler
{
    public static int Attempts;

    public static void Handle(FlakyUpdate message)
    {
        if (++Attempts < 3) throw new ConcurrencyException(typeof(Order), message.Id);
    }
}
