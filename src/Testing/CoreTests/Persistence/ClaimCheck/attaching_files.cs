using System.Text;
using Wolverine.Persistence;
using Wolverine.Persistence.ClaimCheck.Internal;
using Xunit;

namespace CoreTests.Persistence.ClaimCheck;

/// <summary>
/// Attaching a file to delivery options and reading it back out of their headers, with no host in between.
/// </summary>
public class attaching_files : IDisposable
{
    private readonly string _directory =
        Path.Combine(Path.GetTempPath(), "wolverine-attachment-tests-" + Guid.NewGuid().ToString("N"));

    private readonly FileSystemClaimCheckStore theStore;
    private readonly DeliveryOptions theOptions = new();

    public attaching_files()
    {
        theStore = new FileSystemClaimCheckStore(_directory);
    }

    public void Dispose()
    {
        Directory.Delete(_directory, recursive: true);
    }

    private static CancellationToken cancellation => TestContext.Current.CancellationToken;

    private static byte[] bytes(string text) => Encoding.UTF8.GetBytes(text);

    private int payloadCount => Directory.GetFiles(_directory, "*.bin").Length;

    private IMessageAttachments theAttachments => MessageAttachments.For(theOptions.Headers, theStore);

    private async Task<string> readAsync(string name)
    {
        await using var stream = await theAttachments.OpenAsync(name, cancellation);
        using var reader = new StreamReader(stream);
        return await reader.ReadToEndAsync(cancellation);
    }

    [Fact]
    public async Task each_file_is_read_by_its_name()
    {
        await theStore.AttachAsync(theOptions, "report.pdf", new ForwardOnlyStream(bytes("the report")),
            "application/pdf", cancellation);
        await theStore.AttachAsync(theOptions, "photo.jpg", new MemoryStream(bytes("the photo")), "image/jpeg",
            cancellation);

        theAttachments.Files.Select(x => (x.Name, x.ContentType, x.Length)).ShouldBe([
            ("report.pdf", "application/pdf", 10L),
            ("photo.jpg", "image/jpeg", 9L)
        ]);

        (await readAsync("photo.jpg")).ShouldBe("the photo");
        (await readAsync("report.pdf")).ShouldBe("the report");

        // And again, from the start
        (await readAsync("report.pdf")).ShouldBe("the report");
    }

    [Fact]
    public async Task what_is_returned_is_what_the_handler_is_told()
    {
        var attachment = await theStore.AttachAsync(theOptions, "report.pdf", new MemoryStream(bytes("the report")),
            cancellationToken: cancellation);

        attachment.Name.ShouldBe("report.pdf");
        attachment.ContentType.ShouldBe("application/octet-stream");
        theAttachments.Files.ShouldBe([attachment]);

        await theStore.DeleteAsync(attachment.Token, cancellation);
        payloadCount.ShouldBe(0);
    }

    [Theory]
    [InlineData("a,b|c%2C.txt")]
    [InlineData("Überweisung März 2027.pdf")]
    [InlineData("報告書.pdf")]
    [InlineData("  ../etc/passwd\r\n")]
    public async Task any_name_survives_a_header_of_plain_ascii(string name)
    {
        await theStore.AttachAsync(theOptions, name, new MemoryStream(bytes("content")), "text/plain; charset=utf-8",
            cancellation);
        await theStore.AttachAsync(theOptions, "other", new MemoryStream(bytes("other")), "text/plain", cancellation);

        var header = theOptions.Headers[ClaimCheckHeaders.AttachmentsHeaderName]!;
        header.All(x => x is > ' ' and < (char)127).ShouldBeTrue(header);

        theAttachments.Files.Select(x => x.Name).ShouldBe([name, "other"]);
        theAttachments.Files[0].ContentType.ShouldBe("text/plain; charset=utf-8");
        (await readAsync(name)).ShouldBe("content");
    }

    [Fact]
    public async Task a_stream_that_can_seek_is_read_from_its_start()
    {
        var content = new MemoryStream();
        await content.WriteAsync(bytes("just written"), cancellation);

        await theStore.AttachAsync(theOptions, "a.txt", content, cancellationToken: cancellation);

        (await readAsync("a.txt")).ShouldBe("just written");
        content.CanRead.ShouldBeTrue();
    }

    [Fact]
    public async Task a_name_can_be_used_once()
    {
        await theStore.AttachAsync(theOptions, "a.txt", new MemoryStream(bytes("first")),
            cancellationToken: cancellation);

        var second = new ForwardOnlyStream(bytes("second"), _ => throw new Exception("This should not be read"));
        var exception = await Should.ThrowAsync<ArgumentException>(() =>
            theStore.AttachAsync(theOptions, "a.txt", second, cancellationToken: cancellation));

        exception.Message.ShouldContain("There is an attachment named 'a.txt' already.");
        payloadCount.ShouldBe(1);

        // Case sensitive
        await theStore.AttachAsync(theOptions, "A.txt", new MemoryStream(), cancellationToken: cancellation);
        theAttachments.Files.Count.ShouldBe(2);
    }

    [Fact]
    public async Task files_can_be_saved_side_by_side()
    {
        await Task.WhenAll(Enumerable.Range(0, 50).Select(async i =>
        {
            await Task.Yield();
            await theStore.AttachAsync(theOptions, $"{i}.txt", new ForwardOnlyStream(bytes($"content {i}")),
                cancellationToken: cancellation);
        }));

        theAttachments.Files.Count.ShouldBe(50);
        (await readAsync("37.txt")).ShouldBe("content 37");
    }

    [Fact]
    public async Task the_loser_of_a_race_for_a_name_leaves_nothing_behind()
    {
        var racing = new TaskCompletionSource();
        var slow = theStore.AttachAsync(theOptions, "a.txt",
            new ForwardOnlyStream(bytes("slow"), _ => racing.Task), cancellationToken: cancellation);

        await theStore.AttachAsync(theOptions, "a.txt", new MemoryStream(bytes("fast")),
            cancellationToken: cancellation);
        racing.SetResult();

        await Should.ThrowAsync<ArgumentException>(slow);

        (await readAsync("a.txt")).ShouldBe("fast");
        payloadCount.ShouldBe(1);
    }

    [Fact]
    public async Task a_save_that_fails_attaches_nothing()
    {
        await Should.ThrowAsync<IOException>(() => theStore.AttachAsync(theOptions, "a.txt",
            new ForwardOnlyStream(bytes("half"), _ => throw new IOException("gone")),
            cancellationToken: cancellation));

        theAttachments.Files.ShouldBeEmpty();
        payloadCount.ShouldBe(0);
    }

    [Fact]
    public async Task a_file_that_is_saved_can_go_with_another_message_too()
    {
        var attachment = await theStore.AttachAsync(theOptions, "a.txt", new MemoryStream(bytes("shared")),
            cancellationToken: cancellation);

        var next = new DeliveryOptions();
        next.Attach(attachment);

        MessageAttachments.For(next.Headers, theStore).Files.ShouldBe([attachment]);
        payloadCount.ShouldBe(1);

        Should.Throw<ArgumentException>(() => next.Attach(attachment));
    }

    [Fact]
    public async Task asking_for_a_file_that_is_not_there()
    {
        (await Should.ThrowAsync<KeyNotFoundException>(() => theAttachments.OpenAsync("a.txt", cancellation)))
            .Message.ShouldBe("There is no attachment named 'a.txt' on this message, which has none.");

        await theStore.AttachAsync(theOptions, "b.txt", new MemoryStream(), cancellationToken: cancellation);
        await theStore.AttachAsync(theOptions, "c.txt", new MemoryStream(), cancellationToken: cancellation);

        (await Should.ThrowAsync<KeyNotFoundException>(() => theAttachments.OpenAsync("a.txt", cancellation)))
            .Message.ShouldBe("There is no attachment named 'a.txt' on this message. It has: 'b.txt', 'c.txt'.");
    }

    [Fact]
    public void a_header_from_a_newer_version_is_read_and_a_damaged_one_refused()
    {
        theOptions.Headers[ClaimCheckHeaders.AttachmentsHeaderName] = "a.txt|1|text%2Fplain|7|later|still";
        theAttachments.Files.ShouldBe([new MessageAttachment("a.txt", new ClaimCheckToken("1", "text/plain", 7))]);

        theOptions.Headers[ClaimCheckHeaders.AttachmentsHeaderName] = "a.txt|1|text%2Fplain";
        Should.Throw<FormatException>(() => theAttachments.Files);
    }

    [Fact]
    public async Task a_file_can_be_written_as_it_is_saved()
    {
        var attachment = await theStore.AttachAsync(theOptions, "lines.csv", async (target, token) =>
        {
            await using var writer = new StreamWriter(target);
            for (var i = 0; i < 20_000; i++)
            {
                await writer.WriteLineAsync($"{i},some text".AsMemory(), token);
            }
        }, "text/csv", cancellation);

        attachment.Length.ShouldBeGreaterThan(200_000);

        var lines = (await readAsync("lines.csv")).Split(Environment.NewLine);
        lines.Length.ShouldBe(20_001);
        lines[19_999].ShouldBe("19999,some text");
    }

    [Fact]
    public async Task a_writer_that_never_awaits_is_no_different()
    {
        await theStore.AttachAsync(theOptions, "a.bin", (target, _) =>
        {
            for (var i = 0; i < 100; i++)
            {
                target.Write(new byte[10_000]);
            }

            return Task.CompletedTask;
        }, cancellationToken: cancellation);

        theAttachments.Files.Single().Length.ShouldBe(1_000_000);
    }

    [Fact]
    public async Task a_writer_that_fails_attaches_nothing()
    {
        await Should.ThrowAsync<DivideByZeroException>(() => theStore.AttachAsync(theOptions, "a.txt",
            async (target, token) =>
            {
                await target.WriteAsync(new byte[100_000], token);
                throw new DivideByZeroException();
            }, cancellationToken: cancellation));

        theAttachments.Files.ShouldBeEmpty();
        payloadCount.ShouldBe(0);
    }

    [Fact]
    public async Task a_writer_is_told_when_the_save_is_cancelled()
    {
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var told = new TaskCompletionSource();

        await Should.ThrowAsync<OperationCanceledException>(() => theStore.AttachAsync(theOptions, "a.txt",
            async (target, token) =>
            {
                await using var registration = token.Register(told.SetResult);
                await target.WriteAsync(new byte[100_000], token);
                await cancelled.CancelAsync();
                await Task.Delay(Timeout.Infinite, token);
            }, cancellationToken: cancelled.Token));

        await told.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
        theAttachments.Files.ShouldBeEmpty();
        payloadCount.ShouldBe(0);
    }

    [Fact]
    public async Task a_writer_is_stopped_when_the_store_fails()
    {
        var store = new FailingStore();
        var told = new TaskCompletionSource();

        await Should.ThrowAsync<TimeoutException>(() => store.AttachAsync(theOptions, "a.txt",
            async (target, token) =>
            {
                await using var registration = token.Register(told.SetResult);
                await target.WriteAsync(new byte[10_000_000], token);
            }, cancellationToken: cancellation));

        await told.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellation);
        theAttachments.Files.ShouldBeEmpty();
    }

    private class FailingStore : IStreamingClaimCheckStore
    {
        public async Task<ClaimCheckToken> StoreAsync(Stream payload, string contentType,
            CancellationToken cancellationToken = default)
        {
            await payload.ReadExactlyAsync(new byte[10], cancellationToken);
            throw new TimeoutException();
        }

        public Task<Stream> OpenReadAsync(ClaimCheckToken token, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public Task<ClaimCheckToken> StoreAsync(ReadOnlyMemory<byte> payload, string contentType,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task<ReadOnlyMemory<byte>> LoadAsync(ClaimCheckToken token,
            CancellationToken cancellationToken = default) => throw new NotSupportedException();

        public Task DeleteAsync(ClaimCheckToken token, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();
    }
}
