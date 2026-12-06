namespace Wolverine.Transports.Sending;

public interface ISenderProtocol
{
    Task SendBatchAsync(ISenderCallback callback, OutgoingMessageBatch batch);
}

/// <summary>
/// Marker interface that tells Wolverine that the current sender protocol for batching
/// supports native scheduling
/// </summary>
public interface ISenderProtocolWithNativeScheduling : ISenderProtocol;

/// <summary>
/// GH-6229. A sender protocol that can tell whether its broker is reachable without writing anything to the
/// destination. When the protocol of a <see cref="BatchedSender" /> implements this, the sending circuit's resume probe
/// asks the protocol rather than sending a "ping" envelope into the destination, where every other consumer of it
/// would receive a record it cannot read
/// </summary>
public interface ISenderProtocolWithPing : ISenderProtocol
{
    /// <summary>
    /// True only when the probe reached the broker
    /// </summary>
    Task<bool> PingAsync();
}
