namespace Wolverine.Transports;

/// <summary>
///     GH-6792. Optional capability of an <see cref="ITransport" /> that can say how to give it a reply endpoint. Used in
///     the error <c>InvokeAsync&lt;T&gt;()</c> throws at once when a message would go out over this transport with no
///     reply-uri, instead of waiting out the whole timeout for a reply that could never come
/// </summary>
public interface IDescribeReplyEndpointSetup
{
    /// <summary>
    ///     One or two sentences naming the configuration that gives this transport a reply endpoint, without a
    ///     trailing period, like "Turn the system queues on with EnableSystemQueues()"
    /// </summary>
    string DescribeHowToEnableReplies();
}
