using Wolverine.ErrorHandling;
using Wolverine.Runtime;

namespace Wolverine.Persistence.Durability;

/// <summary>
///     GH-6826. An <c>Eager</c> idempotency check found the message claimed by another attempt whose lease
///     (<see cref="DurabilitySettings.IdempotencyLease" />) has not run out. That attempt may still be running, or its
///     process may have died, so this copy is not a duplicate yet: it is retried once the lease ends, when it either finds
///     the message Handled and is discarded, or takes the claim over and runs
/// </summary>
public class IdempotencyLeaseHeldException : Exception
{
    public IdempotencyLeaseHeldException(Envelope envelope, DateTimeOffset leaseExpires, DateTimeOffset now) : base(
        $"Message {envelope.Id} at {envelope.Destination} is claimed by another attempt until {leaseExpires:O}, so it is retried then")
    {
        Envelope = envelope;
        LeaseExpires = leaseExpires;

        // A little past the expiry, so the retry does not find the lease still running
        var remaining = leaseExpires - now;
        RetryAfter = (remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero) + TimeSpan.FromSeconds(1);
    }

    public Envelope Envelope { get; }

    /// <summary>
    ///     When the other attempt's claim runs out
    /// </summary>
    public DateTimeOffset LeaseExpires { get; }

    /// <summary>
    ///     How long to wait before this copy is tried again
    /// </summary>
    public TimeSpan RetryAfter { get; }
}

/// <summary>
///     GH-6826. Built-in rule: a copy of a message whose claim is leased elsewhere is retried after the lease, never
///     discarded as a duplicate or dead-lettered
/// </summary>
internal class RetryAfterIdempotencyLeaseSource : IContinuationSource
{
    public string Description => "Retry once the idempotency claim of another attempt runs out";

    public IContinuation Build(Exception ex, Envelope envelope)
    {
        return new ScheduledRetryContinuation(ex is IdempotencyLeaseHeldException held
            ? held.RetryAfter
            : TimeSpan.FromSeconds(5));
    }
}
