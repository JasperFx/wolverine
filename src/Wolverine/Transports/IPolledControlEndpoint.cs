namespace Wolverine.Transports;

/// <summary>
///     GH-7011: a node control endpoint whose listener finds new messages by polling, so a control message can sit
///     in the destination's queue for up to <see cref="MaximumPollDelay" /> before anything reads it. A request
///     that waits for a reply pays that delay twice, once at each end, and a reply window shorter than that round
///     trip times out on a peer that is alive and answering.
/// </summary>
internal interface IPolledControlEndpoint
{
    /// <summary>
    ///     The longest a control message addressed to this endpoint's node can wait before that node's listener
    ///     reads it.
    /// </summary>
    TimeSpan MaximumPollDelay { get; }
}
