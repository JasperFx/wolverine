namespace Wolverine.Transports.Sending;

/// <summary>
///     GH-6779. A sending agent, or a sender inside one, that can say how many outgoing envelopes it holds in memory
///     right now: handed to it and not yet finished, whether waiting to be sent, waiting in a batch, or being sent at
///     this moment. An envelope is finished once it is sent, fails for good, is dead lettered, or is set aside for
///     retry while the agent is latched (the retry storage is bounded on its own, by
///     <see cref="Wolverine.Configuration.Endpoint.MaximumEnvelopeRetryStorage" />).
/// </summary>
/// <remarks>
///     <para>Outbox recovery reads this to stop claiming more of a destination's outbox while its sending agent holds
///     <see cref="DurabilitySettings.OutboxRecoveryMaxInFlight" /> envelopes or more, so a destination that is slower
///     than the recovery can claim never has more than about that many recovered envelopes in memory.</para>
///     <para>The count is kept with <see cref="Interlocked" /> operations only. It is exact when nothing is moving, and
///     can be off by the handful of envelopes crossing from the agent into its sender at the moment it is read. An
///     envelope a fire-and-forget transport client buffers on its own, after the sender has returned, is not counted.</para>
/// </remarks>
public interface ISendingQueueDepth
{
    /// <summary>
    ///     Envelopes held in memory and in flight right now
    /// </summary>
    int QueueDepth { get; }
}
