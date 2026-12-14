namespace Wolverine.Logging;

#region sample_imessagetracker
/// <summary>
///     Abstraction for Wolverine's message tracking
/// </summary>
public interface IMessageTracker
{
    /// <summary>
    /// Strictly for automated testing support. Simply track a message that will be displayed
    /// in the execution order in any test failures from timeouts with tracked sessions
    /// </summary>
    /// <param name="message"></param>
    void LogStatus(string message);
    
    /// <summary>
    ///     Catch all hook for any exceptions encountered by the messaging
    /// </summary>
    /// <param name="ex"></param>
    /// <param name="correlationId"></param>
    /// <param name="message"></param>
    void LogException(Exception ex, object? correlationId = null, string message = "Exception detected:");

    /// <summary>
    ///     Called when an envelope is successfully sent through a transport
    /// </summary>
    /// <param name="envelope"></param>
    void Sent(Envelope envelope);

    /// <summary>
    ///     Called when an envelope is first received by the current application
    /// </summary>
    /// <param name="envelope"></param>
    void Received(Envelope envelope);

    /// <summary>
    ///     Marks the beginning of message execution
    /// </summary>
    /// <param name="envelope"></param>
    void ExecutionStarted(Envelope envelope);

    /// <summary>
    ///     Marks the end of message execution
    /// </summary>
    /// <param name="envelope"></param>
    void ExecutionFinished(Envelope envelope);

    /// <summary>
    ///     Marks the end of message execution with a failure
    /// </summary>
    /// <param name="envelope"></param>
    /// <param name="exception"></param>
    void ExecutionFinished(Envelope envelope, Exception exception);

    /// <summary>
    ///     Called when a message has been successfully processed
    /// </summary>
    /// <param name="envelope"></param>
    void MessageSucceeded(Envelope envelope);

    /// <summary>
    ///     Called when message execution has failed
    /// </summary>
    /// <param name="envelope"></param>
    /// <param name="ex"></param>
    void MessageFailed(Envelope envelope, Exception ex);

    /// <summary>
    ///     Called when a message is received for which the application has no handler
    /// </summary>
    /// <param name="envelope"></param>
    void NoHandlerFor(Envelope envelope);

    /// <summary>
    ///     Called when a Wolverine application tries to send a message but cannot determine
    ///     any subscribers or matching publishing rules
    /// </summary>
    /// <param name="envelope"></param>
    void NoRoutesFor(Envelope envelope);

    /// <summary>
    ///     Called when Wolverine moves an envelope into the dead letter queue
    /// </summary>
    /// <param name="envelope"></param>
    /// <param name="ex"></param>
    void MovedToErrorQueue(Envelope envelope, Exception ex);

    /// <summary>
    ///     Called when Wolverine discards a received envelope that has expired
    /// </summary>
    /// <param name="envelope"></param>
    void DiscardedEnvelope(Envelope envelope);

    /// <summary>
    ///     GH-6557. Called when an error policy discards a received envelope whose handling failed with
    ///     <paramref name="exception" />, as <c>OnException&lt;T&gt;().Discard()</c> does. A tracked session records the
    ///     exception on the discard, without counting it as an exception detected
    /// </summary>
    /// <param name="envelope"></param>
    /// <param name="exception"></param>
    void DiscardedEnvelope(Envelope envelope, Exception exception) => DiscardedEnvelope(envelope);

    /// <summary>
    /// Called when Wolverine marks an envelope as needing to be requeued
    /// </summary>
    /// <param name="envelope"></param>
    void Requeued(Envelope envelope);
}

#endregion