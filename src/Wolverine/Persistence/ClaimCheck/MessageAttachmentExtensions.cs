using Wolverine.Persistence.ClaimCheck.Internal;

namespace Wolverine.Persistence;

/// <summary>
/// Attach files to a message by name, without the message's type having a property for them. The handler reads them
/// through <see cref="IMessageAttachments"/>.
/// </summary>
public static class MessageAttachmentExtensions
{
    private const string DefaultContentType = "application/octet-stream";

    /// <summary>
    /// Save a file and attach it to the message that <paramref name="options"/> is then sent with. A stream that can
    /// seek is read from its start, any other from where it is, and either is left open.
    /// </summary>
    /// <remarks>
    /// The file is saved by the time this returns, and a message's headers say where. So it is saved once, however
    /// many destinations the message has and however long an outbox keeps it. Should the message never be sent, the
    /// file stays until it is deleted by its <see cref="MessageAttachment.Token"/>, or expires.
    /// </remarks>
    /// <param name="store">The application's store: the <see cref="IClaimCheckStore"/> in its container.</param>
    /// <param name="options">What the message will be sent with.</param>
    /// <param name="name">What the handler asks for the file by. Case sensitive.</param>
    /// <param name="content">The file.</param>
    /// <param name="contentType">MIME content type of the file.</param>
    /// <param name="cancellationToken">Stops the save, and leaves nothing behind.</param>
    /// <exception cref="ArgumentException">The options have a file of that name already.</exception>
    public static Task<MessageAttachment> AttachAsync(
        this IClaimCheckStore store,
        DeliveryOptions options,
        string name,
        Stream content,
        string contentType = DefaultContentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(content);

        return attachAsync(store, options, name, () =>
        {
            if (content.CanSeek)
            {
                content.Position = 0;
            }

            return store.StoreAsync(content, contentType, cancellationToken);
        });
    }

    /// <summary>
    /// Save a file that is written as it is saved, and attach it to the message that <paramref name="options"/> is
    /// then sent with. For content that is made rather than read, which would otherwise be held in memory first.
    /// </summary>
    /// <param name="store">The application's store: the <see cref="IClaimCheckStore"/> in its container.</param>
    /// <param name="options">What the message will be sent with.</param>
    /// <param name="name">What the handler asks for the file by. Case sensitive.</param>
    /// <param name="writer">
    /// Writes the file. It runs beside the save, and its token is cancelled when the save fails or is cancelled.
    /// Should it throw, nothing is saved and nothing attached.
    /// </param>
    /// <param name="contentType">MIME content type of the file.</param>
    /// <param name="cancellationToken">Stops the save, and leaves nothing behind.</param>
    /// <exception cref="ArgumentException">The options have a file of that name already.</exception>
    public static Task<MessageAttachment> AttachAsync(
        this IClaimCheckStore store,
        DeliveryOptions options,
        string name,
        Func<Stream, CancellationToken, Task> writer,
        string contentType = DefaultContentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(writer);

        return attachAsync(store, options, name, () => WriterPipe.ReadAsync(writer,
            (content, token) => store.StoreAsync(content, contentType, token), cancellationToken));
    }

    /// <summary>
    /// Attach a file that is saved already: one that arrived on the message being handled, or that another message
    /// was sent with. Nothing is copied, so each message reads the same content.
    /// </summary>
    /// <exception cref="ArgumentException">The options have a file of that name already.</exception>
    public static void Attach(this DeliveryOptions options, MessageAttachment attachment)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(attachment);

        // Files may be saved side by side, and a dictionary of headers cannot be written to that way
        lock (options)
        {
            assertNameIsFree(options, attachment.Name);
            AttachmentsHeader.Add(options.Headers, attachment);
        }
    }

    private static async Task<MessageAttachment> attachAsync(
        IClaimCheckStore store,
        DeliveryOptions options,
        string name,
        Func<Task<ClaimCheckToken>> save)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(name);

        // Asked before the save, so that a name used twice costs no upload
        lock (options)
        {
            assertNameIsFree(options, name);
        }

        var attachment = new MessageAttachment(name, await save().ConfigureAwait(false));

        try
        {
            options.Attach(attachment);
        }
        catch
        {
            // Another file took the name while this one was being saved
            await store.DeleteAsync(attachment.Token, CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        return attachment;
    }

    private static void assertNameIsFree(DeliveryOptions options, string name)
    {
        if (AttachmentsHeader.Read(options.Headers).Any(x => x.Name == name))
        {
            throw new ArgumentException($"There is an attachment named '{name}' already.", nameof(name));
        }
    }
}
