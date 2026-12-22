using JasperFx.Core;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.RabbitMQ;

namespace TutorialSamples.DeadLetters;

// Stands in for a downstream system that can be broken, then fixed
public class PaymentGateway
{
    public bool IsBroken { get; set; }
    public List<int> Processed { get; } = [];
}

#region sample_dead_letters_failing_handler
public record ProcessOrder(int OrderId, string PaymentMethod);

public class InvalidPaymentException(string message) : Exception(message);

public static class ProcessOrderHandler
{
    public static void Handle(ProcessOrder command, PaymentGateway gateway)
    {
        if (gateway.IsBroken)
        {
            throw new InvalidPaymentException("The payment gateway refused the payment method");
        }

        // ... otherwise process the order normally
        gateway.Processed.Add(command.OrderId);
    }
}
#endregion

public static class DeadLetterSamples
{
    public static void Configure(WolverineOptions opts)
    {
        #region sample_dead_letters_straight_to_error_queue
        // There's no point in trying this one again as is. Park it right away
        // for a person to look at
        opts.Policies.OnException<InvalidPaymentException>().MoveToErrorQueue();
        #endregion
    }

    public static void ForwardNativeDeadLetters(WolverineOptions opts)
    {
        #region sample_dead_letters_forward_native_to_database
        opts.UseRabbitMq()
            .AutoProvision()

            // Read the RabbitMQ dead letter queue in the background, and copy every
            // message in it to the dead letter table of the application's database
            .EnableDeadLetterQueueRecovery();
        #endregion

        opts.ListenToRabbitQueue("tutorial-dead-letters-orders");
        opts.PublishMessage<ProcessOrder>().ToRabbitQueue("tutorial-dead-letters-orders");
    }

    #region sample_dead_letters_replay_by_exception_type
    public static async Task ReplayAsync(IMessageStore store)
    {
        // Mark everything that failed with a particular exception type as replayable
        await store.DeadLetters.MarkDeadLetterEnvelopesAsReplayableAsync(typeof(InvalidPaymentException).FullName!);
    }
    #endregion

    #region sample_dead_letters_query
    public static async Task<DeadLetterEnvelopeResults> StillStuckAsync(IMessageStore store)
    {
        // Everything still stuck (not yet queued for replay) after a fix went out.
        // Leave Replayable as null to get both kinds
        return await store.DeadLetters.QueryAsync(
            new DeadLetterEnvelopeQuery(TimeRange.AllTime()) { Replayable = false },
            CancellationToken.None);
    }
    #endregion

    #region sample_dead_letters_query_by_header
    public static async Task ReplayOneScheduleAsync(IMessageStore store)
    {
        var query = new DeadLetterEnvelopeQuery { MessageType = "NightlyReport" }
            .Header(RecurringMessage.HeaderKey, "nightly-report");

        var fromTheSchedule = await store.DeadLetters.QueryAsync(query, CancellationToken.None);

        // The same query works for the bulk operations
        await store.DeadLetters.ReplayAsync(query, CancellationToken.None);
    }
    #endregion
}
