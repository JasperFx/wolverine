using System.Collections.Concurrent;
using JasperFx.Core;
using Wolverine;
using Wolverine.ErrorHandling;

namespace TutorialSamples.Resiliency;

public record ChargeCard(Guid PaymentId, decimal Amount);

public record CardCharged(Guid PaymentId);

// The four ways the payment gateway lets us down
public class GatewayTimeoutException() : Exception("The gateway didn't answer in time");

public class RateLimitedException() : Exception("Too many requests to the gateway");

public class CardDeclinedException() : Exception("The card was declined");

public class GatewayDownException() : Exception("The gateway is down for maintenance");

public interface IPaymentGateway
{
    Task ChargeAsync(Guid paymentId, decimal amount);
}

#region sample_resiliency_handler

public static class ChargeCardHandler
{
    // Nothing in here about failure. The handler does the work, and lets
    // exceptions out. The error handling policies decide what happens next
    public static async Task<CardCharged> Handle(ChargeCard command, IPaymentGateway gateway)
    {
        await gateway.ChargeAsync(command.PaymentId, command.Amount);

        return new CardCharged(command.PaymentId);
    }
}

#endregion

public static class CardChargedHandler
{
    public static readonly ConcurrentBag<Guid> Charged = [];

    public static void Handle(CardCharged message) => Charged.Add(message.PaymentId);
}

public static class PaymentQueue
{
    public static void Configure(WolverineOptions opts)
    {
        #region sample_resiliency_payment_queue

        // Everything that calls the payment gateway goes through one queue of its own
        opts.PublishMessage<ChargeCard>().ToLocalQueue("payments");

        #endregion
    }

    public static void MakeDurable(WolverineOptions opts)
    {
        #region sample_resiliency_durable_payment_queue

        opts.LocalQueue("payments")

            // A ChargeCard waiting in this queue is in the database, and survives a restart.
            // This needs message persistence, such as PersistMessagesWithPostgresql()
            .UseDurableInbox()

            // A local queue has to be durable to have a circuit breaker
            .CircuitBreaker(cb =>
            {
                // Trip when more than a quarter of the messages fail...
                cb.FailurePercentageThreshold = 25;

                // ...out of at least ten messages in the last five minutes
                cb.MinimumThreshold = 10;
                cb.TrackingPeriod = 5.Minutes();

                // Then stop for a minute before trying the queue again
                cb.PauseTime = 1.Minutes();

                // A declined card says nothing about the health of the gateway
                cb.Exclude<CardDeclinedException>();
            });

        #endregion
    }
}

public static class ResiliencyPolicies
{
    public static void Configure(WolverineOptions opts)
    {
        #region sample_resiliency_policies

        // A blip. Try again right away, a little slower each time, in the same thread.
        // After the third retry fails, the message goes to the dead letter queue
        opts.OnException<GatewayTimeoutException>()
            .RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());

        // We're being told to slow down. Put the message away and come back to it
        // later, so the queue can get on with other messages in the meantime
        opts.OnException<RateLimitedException>()
            .ScheduleRetry(1.Minutes(), 5.Minutes(), 30.Minutes());

        // Trying again can't help. Don't waste the attempts
        opts.OnException<CardDeclinedException>()
            .MoveToErrorQueue();

        // Nothing is going to work for a while. Put this message back, and
        // stop taking messages from this queue for ten minutes
        opts.OnException<GatewayDownException>()
            .Requeue().AndPauseProcessing(10.Minutes());

        #endregion
    }
}

// Fails each payment in the way, and as many times, as a test tells it to
public class ScriptedPaymentGateway : IPaymentGateway
{
    public ConcurrentDictionary<Guid, Queue<Exception>> Failures { get; } = new();
    public ConcurrentDictionary<Guid, int> Attempts { get; } = new();

    public void FailWith<T>(Guid paymentId, int times) where T : Exception, new()
        => Failures[paymentId] = new Queue<Exception>(Enumerable.Range(0, times).Select(_ => (Exception)new T()));

    public Task ChargeAsync(Guid paymentId, decimal amount)
    {
        Attempts.AddOrUpdate(paymentId, 1, (_, count) => count + 1);

        if (Failures.TryGetValue(paymentId, out var failures) && failures.TryDequeue(out var exception))
        {
            throw exception;
        }

        return Task.CompletedTask;
    }
}
