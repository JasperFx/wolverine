namespace Wolverine.Transports;

/// <summary>
///     GH-6482. Marks a listener whose deliveries can be held unsettled for a short delay before
///     <see cref="IChannelCallback.DeferAsync" /> hands them back to the broker, which is how Wolverine gives a
///     transport with no native scheduled redelivery a delayed requeue.
/// </summary>
/// <remarks>
///     Only for a transport whose broker bounds how many unsettled deliveries a consumer holds (a prefetch), so
///     holding them makes the broker stop delivering rather than piling them up in memory, and whose deliveries do not
///     expire while they are held. RabbitMQ is the one that needs it: its <c>DeferAsync</c> puts the message straight
///     back on the queue, so a source deferred during a global partitioning re-route cool-down came straight back and
///     the listener spun until the cool-down ended. A listener that implements
///     <see cref="ISupportNativeScheduling" /> schedules the redelivery instead and never needs this.
/// </remarks>
internal interface ISupportDelayedRequeue;
