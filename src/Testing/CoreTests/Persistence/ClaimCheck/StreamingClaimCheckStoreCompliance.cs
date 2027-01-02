using Shouldly;
using Wolverine.Persistence;
using Xunit;

namespace CoreTests.Persistence.ClaimCheck;

/// <summary>
/// What every <see cref="IStreamingClaimCheckStore"/> has to do. Linked into the test projects of the other
/// backends, which each supply their store.
/// </summary>
public abstract class StreamingClaimCheckStoreCompliance
{
    private const string ContentType = "application/pdf";

    protected abstract IStreamingClaimCheckStore theStore { get; }

    /// <summary>How many payloads there are in <see cref="theStore"/>, whole or in part.</summary>
    protected abstract Task<int> countPayloadsAsync();

    private static CancellationToken cancellation => TestContext.Current.CancellationToken;

    private static byte[] payloadOf(int length)
    {
        var payload = new byte[length];
        new Random(length).NextBytes(payload);
        return payload;
    }

    private static async Task<byte[]> readAllAsync(Stream stream)
    {
        var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellation);
        return buffer.ToArray();
    }

    private async Task<byte[]> openAndReadAsync(ClaimCheckToken token)
    {
        await using var stream = await theStore.OpenReadAsync(token, cancellation);
        return await readAllAsync(stream);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(20_000)]
    [InlineData(3_000_000)]
    public async Task a_source_that_cannot_seek_round_trips(int length)
    {
        var payload = payloadOf(length);
        var source = new ForwardOnlyStream(payload);

        var token = await theStore.StoreAsync(source, ContentType, cancellation);

        token.Id.ShouldNotBeNullOrWhiteSpace();
        token.ContentType.ShouldBe(ContentType);
        token.Length.ShouldBe(length);
        source.WasDisposed.ShouldBeFalse();

        (await openAndReadAsync(token)).SequenceEqual(payload).ShouldBeTrue();
    }

    [Fact]
    public async Task a_source_that_can_seek_is_read_from_where_it_is_and_left_open()
    {
        var payload = payloadOf(10_000);
        var source = new MemoryStream(payload) { Position = 2_500 };

        var token = await theStore.StoreAsync(source, ContentType, cancellation);

        token.Length.ShouldBe(7_500);
        source.CanRead.ShouldBeTrue();
        source.Position.ShouldBe(10_000);

        (await openAndReadAsync(token)).SequenceEqual(payload.Skip(2_500)).ShouldBeTrue();
    }

    [Fact]
    public async Task a_payload_stored_as_a_stream_loads_as_bytes()
    {
        var payload = payloadOf(20_000);

        var token = await theStore.StoreAsync(new ForwardOnlyStream(payload), ContentType, cancellation);

        (await theStore.LoadAsync(token, cancellation)).ToArray().SequenceEqual(payload).ShouldBeTrue();
    }

    [Fact]
    public async Task a_payload_stored_as_bytes_opens_as_a_stream()
    {
        var payload = payloadOf(20_000);

        var token = await theStore.StoreAsync(payload, ContentType, cancellation);

        (await openAndReadAsync(token)).SequenceEqual(payload).ShouldBeTrue();
    }

    [Fact]
    public async Task each_open_is_a_read_of_its_own()
    {
        var payload = payloadOf(20_000);
        var token = await theStore.StoreAsync(new ForwardOnlyStream(payload), ContentType, cancellation);

        await using var first = await theStore.OpenReadAsync(token, cancellation);
        await first.ReadExactlyAsync(new byte[5_000], cancellation);

        (await openAndReadAsync(token)).SequenceEqual(payload).ShouldBeTrue();
        (await readAllAsync(first)).SequenceEqual(payload.Skip(5_000)).ShouldBeTrue();
    }

    [Fact]
    public async Task a_stream_that_was_not_read_to_its_end_can_be_disposed_and_the_payload_deleted()
    {
        var token = await theStore.StoreAsync(new ForwardOnlyStream(payloadOf(3_000_000)), ContentType, cancellation);

        await using (var stream = await theStore.OpenReadAsync(token, cancellation))
        {
            await stream.ReadExactlyAsync(new byte[5_000], cancellation);
        }

        await theStore.DeleteAsync(token, cancellation);

        (await countPayloadsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task opening_a_missing_payload_fails_as_loading_one_does()
    {
        var token = new ClaimCheckToken("missing", ContentType, 1);

        var loading = await Should.ThrowAsync<Exception>(() => theStore.LoadAsync(token, cancellation));
        var opening = await Should.ThrowAsync<Exception>(() => theStore.OpenReadAsync(token, cancellation));

        opening.GetType().ShouldBe(loading.GetType());
        opening.Message.ShouldBe(loading.Message);
    }

    [Fact]
    public async Task a_source_that_fails_part_way_leaves_nothing_behind()
    {
        var source = new ForwardOnlyStream(payloadOf(500_000), _ => throw new IOException("The source went away"));

        var exception = await Should.ThrowAsync<IOException>(() =>
            theStore.StoreAsync(source, ContentType, cancellation));

        exception.Message.ShouldBe("The source went away");
        (await countPayloadsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task a_cancelled_store_is_reported_as_one_and_leaves_nothing_behind()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(cancellation);

        // All of it has been read and the end never comes, so only the cancellation can end this
        var source = new ForwardOnlyStream(payloadOf(500_000), async token =>
        {
            cancelled.CancelAfter(50);
            await Task.Delay(Timeout.Infinite, token);
        });

        await Should.ThrowAsync<OperationCanceledException>(() =>
            theStore.StoreAsync(source, ContentType, cancelled.Token));

        (await countPayloadsAsync()).ShouldBe(0);
    }

    [Fact]
    public async Task a_content_type_is_required()
    {
        await Should.ThrowAsync<ArgumentException>(() =>
            theStore.StoreAsync(new ForwardOnlyStream([1]), string.Empty, cancellation));

        (await countPayloadsAsync()).ShouldBe(0);
    }
}
