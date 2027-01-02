namespace Wolverine.Persistence;

/// <summary>
/// The files attached to the message being handled. Take it as an argument of a message handler.
/// </summary>
public interface IMessageAttachments
{
    /// <summary>
    /// What is attached, in the order it was. These details travel with the message, so reading them does not
    /// call the store.
    /// </summary>
    IReadOnlyList<MessageAttachment> Files { get; }

    /// <summary>
    /// Open a file for reading. Each call is a new read from the start, so a retried handler reads the whole file
    /// again. Dispose the stream, which may hold a connection to the store until then.
    /// </summary>
    /// <exception cref="KeyNotFoundException">There is no file of that name on the message.</exception>
    Task<Stream> OpenAsync(string name, CancellationToken cancellationToken = default);
}
