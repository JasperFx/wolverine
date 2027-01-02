using Wolverine.Persistence;
using Xunit;

namespace CoreTests.Persistence.ClaimCheck;

/// <summary>
/// <see cref="ClaimCheckStoreStreamExtensions"/> over a store that cannot stream, and the stream that closes what
/// it reads through.
/// </summary>
public class streaming_through_any_store
{
    private static CancellationToken cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task a_store_that_cannot_stream_is_given_bytes_and_read_as_a_stream()
    {
        var store = new RecordingInMemoryClaimCheckStore();
        var payload = Enumerable.Range(0, 10_000).Select(x => (byte)x).ToArray();

        var token = await store.StoreAsync(new ForwardOnlyStream(payload), "application/pdf", cancellation);

        token.Length.ShouldBe(payload.Length);
        store.StoreCount.ShouldBe(1);

        await using var stream = await store.OpenReadAsync(token, cancellation);
        var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellation);

        buffer.ToArray().ShouldBe(payload);
        stream.CanWrite.ShouldBeFalse();
        store.LoadCount.ShouldBe(1);
    }

    [Fact]
    public async Task a_store_that_can_stream_is_handed_the_stream()
    {
        IClaimCheckStore store = new StreamingOnlyStore();
        var source = new ForwardOnlyStream([1, 2, 3]);

        await store.StoreAsync(source, "application/pdf", cancellation);
        await using var opened = await store.OpenReadAsync(new ClaimCheckToken("1", "application/pdf", 3), cancellation);

        ((StreamingOnlyStore)store).Stored.ShouldBeSameAs(source);
        opened.ShouldBeSameAs(source);
    }

    private static ValueTask disposeAsync(Stream stream, bool asynchronously)
    {
        if (asynchronously)
        {
            return stream.DisposeAsync();
        }

#pragma warning disable VSTHRD103 // The synchronous one is what this is about
        stream.Dispose();
#pragma warning restore VSTHRD103
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task disposing_a_read_closes_what_it_reads_through_once_and_in_order(bool asynchronously)
    {
        var closed = new List<string>();
        var stream = new ClaimCheckReadStream(new MemoryStream(), new Owned("reader", closed),
            new Owned("connection", closed));

        for (var i = 0; i < 2; i++)
        {
            await disposeAsync(stream, asynchronously);
        }

        closed.ShouldBe(["reader", "connection"]);
        stream.CanRead.ShouldBeFalse();
    }

    [Fact]
    public async Task what_fails_to_close_does_not_keep_the_rest_open()
    {
        var closed = new List<string>();
        var stream = new ClaimCheckReadStream(new MemoryStream(), new Owned("reader", closed, fails: true),
            new Owned("connection", closed));

        await Should.ThrowAsync<DivideByZeroException>(async () => await stream.DisposeAsync());

        closed.ShouldBe(["reader", "connection"]);
    }

    private class Owned(string name, List<string> closed, bool fails = false) : IAsyncDisposable
    {
        public ValueTask DisposeAsync()
        {
            closed.Add(name);
            return fails ? throw new DivideByZeroException() : ValueTask.CompletedTask;
        }
    }

    private class StreamingOnlyStore : IStreamingClaimCheckStore
    {
        public Stream? Stored { get; private set; }

        public Task<ClaimCheckToken> StoreAsync(Stream payload, string contentType,
            CancellationToken cancellationToken = default)
        {
            Stored = payload;
            return Task.FromResult(new ClaimCheckToken("1", contentType, 3));
        }

        public Task<Stream> OpenReadAsync(ClaimCheckToken token, CancellationToken cancellationToken = default)
            => Task.FromResult(Stored!);

        public Task<ClaimCheckToken> StoreAsync(ReadOnlyMemory<byte> payload, string contentType,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>> LoadAsync(ClaimCheckToken token,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task DeleteAsync(ClaimCheckToken token, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
