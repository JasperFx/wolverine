using Microsoft.Extensions.DependencyInjection;
using Wolverine.Persistence.ClaimCheck.Internal;
using Wolverine.Runtime;

namespace Wolverine.Persistence;

/// <summary>
/// The <see cref="IMessageAttachments"/> of a message, read out of its headers.
/// </summary>
public sealed class MessageAttachments : IMessageAttachments
{
    private readonly Func<IClaimCheckStore> _store;

    private MessageAttachments(IReadOnlyList<MessageAttachment> files, Func<IClaimCheckStore> store)
    {
        Files = files;
        _store = store;
    }

    public IReadOnlyList<MessageAttachment> Files { get; }

    /// <summary>
    /// The files attached to the message <paramref name="context"/> is handling. Called by generated handler code.
    /// </summary>
    public static IMessageAttachments For(MessageContext context)
    {
        ArgumentNullException.ThrowIfNull(context);

        // No envelope is no message being handled, and so no files
        var envelope = context.Envelope;
        if (envelope is null)
        {
            return new MessageAttachments([], () => resolveStore(context.Runtime.Services));
        }

        // The handler of a batch is given many messages and one of these, which could not say whose file is whose.
        // Saying nothing would look like there being none.
        if (envelope.Batch?.Any(x => x.Headers.ContainsKey(ClaimCheckHeaders.AttachmentsHeaderName)) == true)
        {
            throw new InvalidOperationException(
                $"{nameof(IMessageAttachments)} is for the files of one message, and this handler is given a batch of " +
                "them, some with files attached. Handle messages that carry attachments one at a time.");
        }

        // The store is not looked for until a file is opened, so handling a message that has none asks for none
        return new MessageAttachments(AttachmentsHeader.Read(envelope.Headers),
            () => resolveStore(context.Runtime.Services));
    }

    /// <summary>
    /// The files described by a message's headers, read from <paramref name="store"/>. With the headers of the
    /// <see cref="DeliveryOptions"/> the files were attached to, this is what a handler would be given: of use for
    /// testing one without a host.
    /// </summary>
    public static IMessageAttachments For(IReadOnlyDictionary<string, string?> headers, IClaimCheckStore store)
    {
        ArgumentNullException.ThrowIfNull(headers);
        ArgumentNullException.ThrowIfNull(store);

        return new MessageAttachments(AttachmentsHeader.Read(headers), () => store);
    }

    public async Task<Stream> OpenAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(name);

        foreach (var file in Files)
        {
            if (file.Name == name)
            {
                return await _store().OpenReadAsync(file.Token, cancellationToken).ConfigureAwait(false);
            }
        }

        throw new KeyNotFoundException(Files.Count == 0
            ? $"There is no attachment named '{name}' on this message, which has none."
            : $"There is no attachment named '{name}' on this message. It has: " +
              string.Join(", ", Files.Select(x => $"'{x.Name}'")) + ".");
    }

    private static IClaimCheckStore resolveStore(IServiceProvider services)
    {
        return services.GetService<IClaimCheckStore>() ?? throw new InvalidOperationException(
            $"There is no {nameof(IClaimCheckStore)} to read a message's attachments from. Call " +
            $"{nameof(WolverineOptionsClaimCheckExtensions.UseClaimCheck)}() on {nameof(WolverineOptions)}, with the " +
            "same store the sender of the message uses.");
    }
}
