using System.Runtime.InteropServices;

namespace Wolverine.Persistence;

/// <summary>
/// Store and read claim-check payloads as streams through any <see cref="IClaimCheckStore"/>. A store that
/// implements <see cref="IStreamingClaimCheckStore"/> streams them. Any other holds the payload in memory, as it
/// always has.
/// </summary>
public static class ClaimCheckStoreStreamExtensions
{
    /// <summary>
    /// Persist everything from the current position of <paramref name="payload"/> to its end.
    /// </summary>
    public static async Task<ClaimCheckToken> StoreAsync(
        this IClaimCheckStore store,
        Stream payload,
        string contentType,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(payload);

        if (store is IStreamingClaimCheckStore streaming)
        {
            return await streaming.StoreAsync(payload, contentType, cancellationToken).ConfigureAwait(false);
        }

        using var buffer = new MemoryStream();
        await payload.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);

        return await store
            .StoreAsync(buffer.GetBuffer().AsMemory(0, (int)buffer.Length), contentType, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Open the payload stored under <paramref name="token"/> for reading. The caller disposes the stream.
    /// </summary>
    public static async Task<Stream> OpenReadAsync(
        this IClaimCheckStore store,
        ClaimCheckToken token,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(token);

        if (store is IStreamingClaimCheckStore streaming)
        {
            return await streaming.OpenReadAsync(token, cancellationToken).ConfigureAwait(false);
        }

        var payload = await store.LoadAsync(token, cancellationToken).ConfigureAwait(false);

        return MemoryMarshal.TryGetArray(payload, out var segment)
            ? new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false)
            : new MemoryStream(payload.ToArray(), writable: false);
    }
}
