using Wolverine.Persistence;

namespace CoreTests.Persistence.ClaimCheck;

public static class StreamingSamples
{
    #region sample_streaming_claim_check_payloads

    public static async Task copy_report(IClaimCheckStore store, string path, CancellationToken cancellation)
    {
        ClaimCheckToken token;
        await using (var source = File.OpenRead(path))
        {
            // Read as it is stored, a buffer at a time. The source need not be seekable.
            token = await store.StoreAsync(source, "application/pdf", cancellation);
        }

        // Each open is a new read from the start. Dispose the stream: until then it may hold a connection.
        await using var stored = await store.OpenReadAsync(token, cancellation);
        await using var target = File.Create(path + ".copy");
        await stored.CopyToAsync(target, cancellation);
    }

    #endregion
}
