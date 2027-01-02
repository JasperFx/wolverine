namespace Wolverine.Persistence;

/// <summary>
/// Optional capability for an <see cref="IClaimCheckStore"/> that can write and read a payload as a stream,
/// without holding the whole of it in memory.
/// </summary>
/// <remarks>
/// A separate interface rather than more methods on <see cref="IClaimCheckStore"/>, for the reason
/// <see cref="IClaimCheckStoreWithExpiration"/> is one: adding to the core contract would break every
/// third-party backend. Code that does not know which backend it has can call the extension methods of
/// <see cref="ClaimCheckStoreStreamExtensions"/>, which stream where the store can and buffer where it cannot.
/// </remarks>
public interface IStreamingClaimCheckStore : IClaimCheckStore
{
    /// <summary>
    /// Persist everything from the current position of <paramref name="payload"/> to its end, and return the
    /// token that refers to it. The stream need not be seekable, and is left open.
    /// </summary>
    /// <remarks>
    /// When this throws, nothing of the payload may be left behind: no token was returned for the caller to
    /// delete it by.
    /// </remarks>
    Task<ClaimCheckToken> StoreAsync(
        Stream payload,
        string contentType,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Open the payload stored under <paramref name="token"/> for reading. Each call is a new read from the
    /// start. The caller disposes the stream, which may hold a connection to the backend until then.
    /// </summary>
    Task<Stream> OpenReadAsync(
        ClaimCheckToken token,
        CancellationToken cancellationToken = default);
}
