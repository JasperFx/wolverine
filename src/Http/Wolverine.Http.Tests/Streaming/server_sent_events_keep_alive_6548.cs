using System.Diagnostics;
using System.Net.ServerSentEvents;
using System.Runtime.CompilerServices;
using System.Text;
using Alba;
using Bobcat;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Http.Resources;
using WolverineWebApi.Streaming;

namespace Wolverine.Http.Tests.Streaming;

// GH-6548: [StreamResponse(KeepAliveSeconds = n)] writes a ": keep-alive" comment whenever a Server-Sent Events stream
// has been idle for n seconds, and stops when the client goes away
public class server_sent_events_keep_alive_6548(AppFixture fixture) : IntegrationContext(fixture)
{
    [Theory]
    [InlineData("/stream/keep-alive")]
    [InlineData("/stream/keep-alive/plain")]
    public async Task an_idle_gap_is_filled_with_keep_alive_comments(string route)
    {
        var result = await Scenario(x =>
        {
            x.Get.Url(route + "?gapMilliseconds=2600");
            x.ContentTypeShouldBe("text/event-stream");
        });

        var text = await result.ReadAsTextAsync();

        // Two events, and the comments that kept the connection alive between them
        var blocks = text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        var events = blocks.Where(x => !x.StartsWith(':')).ToArray();
        var comments = blocks.Where(x => x.StartsWith(':')).ToArray();

        events.Length.ShouldBe(2);
        events.ShouldAllBe(x => x.Contains("data: {"));
        comments.Length.ShouldBeGreaterThanOrEqualTo(2);
        comments.ShouldAllBe(x => x == ": keep-alive");

        // Every comment sits in the gap, after the first event and before the second
        Array.IndexOf(blocks, comments.First()).ShouldBeGreaterThan(Array.IndexOf(blocks, events[0]));
        Array.LastIndexOf(blocks, comments.Last()).ShouldBeLessThan(Array.LastIndexOf(blocks, events[1]));
    }

    [Fact]
    public async Task no_comment_is_written_while_events_keep_flowing()
    {
        var result = await Scenario(x => x.Get.Url("/stream/keep-alive?gapMilliseconds=50"));

        (await result.ReadAsTextAsync()).ShouldNotContain(": keep-alive");
    }

    [Fact]
    public async Task the_client_going_away_ends_an_idle_stream()
    {
        using var aborted = new CancellationTokenSource(TimeSpan.FromMilliseconds(2300));
        var watch = Stopwatch.StartNew();

        // Left alone, this stream would sit idle for a minute
        var result = await Scenario(x =>
        {
            x.Get.Url("/stream/keep-alive?gapMilliseconds=60000");
            x.ConfigureHttpContext(c => c.RequestAborted = aborted.Token);
        });

        watch.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(20));

        var text = await result.ReadAsTextAsync();
        text.ShouldContain(": keep-alive");
        text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Count(x => !x.StartsWith(':')).ShouldBe(1);
    }

    [Fact]
    public async Task comments_are_written_at_the_interval_and_stop_on_cancellation()
    {
        var body = new TimedWritesStream();
        using var aborted = new CancellationTokenSource();
        var context = buildContext(body, aborted.Token);

        // Nothing is ever produced: the only output is the keep-alive comments
        var writing = HttpHandler.WriteServerSentEventsAsync(context, idle<string>(CancellationToken.None), TimeSpan.FromMilliseconds(100));

        await Task.Delay(650, TestContext.Current.CancellationToken);
        await aborted.CancelAsync();
        await writing.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        var written = body.Writes;
        written.ShouldAllBe(x => x.Text == ": keep-alive\n\n");
        written.Count.ShouldBeInRange(3, 7);

        // Nothing more once the client has gone
        (await SpecAssert.ContinuallyAsync("body.Writes.Count", () => body.Writes.Count, written.Count, TimeSpan.FromMilliseconds(400), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("body.Writes.Count stays written.Count for 400ms");
    }

    [Fact]
    public async Task a_source_that_ignores_the_token_does_not_hold_up_the_end_of_the_response()
    {
        var body = new TimedWritesStream();
        using var aborted = new CancellationTokenSource();
        var context = buildContext(body, aborted.Token);
        var neverEnds = new TaskCompletionSource();

        var writing = HttpHandler.WriteServerSentEventsAsync(context, ignoresTheToken(neverEnds),
            TimeSpan.FromMilliseconds(100));

        await Task.Delay(250, TestContext.Current.CancellationToken);
        await aborted.CancelAsync();

        // The response is done even though the source is still waiting
        await writing.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        var count = body.Writes.Count;
        count.ShouldBeGreaterThan(0);

        (await SpecAssert.ContinuallyAsync("body.Writes.Count", () => body.Writes.Count, count, TimeSpan.FromMilliseconds(300), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("body.Writes.Count stays count for 300ms");

        neverEnds.SetResult();
    }

    [Fact]
    public async Task without_a_keep_alive_nothing_is_written_to_an_idle_stream()
    {
        var body = new TimedWritesStream();
        using var aborted = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        var context = buildContext(body, aborted.Token);

        await HttpHandler.WriteServerSentEventsAsync(context, idle<string>(CancellationToken.None))
            .WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        body.Writes.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("/stream/keep-alive")]
    [InlineData("/stream/keep-alive/plain")]
    [InlineData("/stream/alerts")]
    public void open_api_describes_a_keep_alive_stream_exactly_as_any_other_event_stream(string route)
    {
        // Comments are not events: the statuses, content type and item type are those of a stream without them
        describe(route).ShouldBe(describe("/stream/ticks/sse"));
        describe(route).ShouldContain("200 PriceTick text/event-stream");
        describe(route).ShouldContain(x => x.StartsWith("404"));
    }

    [Fact]
    public void a_keep_alive_is_refused_on_a_stream_that_is_not_server_sent_events()
    {
        var method = typeof(KeepAliveMisuse).GetMethod(nameof(KeepAliveMisuse.NdJson))!;

        Should.Throw<InvalidHttpEndpointException>(() =>
                StreamedResponse.TryRead(method, method.ReturnType))
            .Message.ShouldContain("Server-Sent Events");
    }

    [Fact]
    public async Task the_generated_code_passes_the_interval()
    {
        HttpChains.ChainFor("GET", "/stream/alerts")!.StreamedResponse!.KeepAlive.ShouldBe(TimeSpan.FromSeconds(15));

        // A request compiles the chain
        await Scenario(x => x.Get.Url("/stream/keep-alive?gapMilliseconds=0"));
        await Scenario(x => x.Get.Url("/stream/ticks/sse?count=1"));

        HttpChains.ChainFor("GET", "/stream/keep-alive")!.SourceCode.ShouldNotBeNull()
            .ShouldContain("System.TimeSpan.FromSeconds(1.0)");

        // An endpoint without a keep-alive generates exactly what it did before
        HttpChains.ChainFor("GET", "/stream/ticks/sse")!.SourceCode.ShouldNotBeNull().ShouldNotContain("TimeSpan");
    }

    private string[] describe(string route)
    {
        return EndpointFor(route).Metadata.OfType<IProducesResponseTypeMetadata>()
            .Select(x => $"{x.StatusCode} {x.Type?.Name} {string.Join(",", x.ContentTypes)}".Trim())
            .Distinct()
            .OrderBy(x => x)
            .ToArray();
    }

    private static DefaultHttpContext buildContext(Stream body, CancellationToken aborted)
    {
        var context = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().BuildServiceProvider(),
            RequestAborted = aborted
        };
        context.Response.Body = body;
        return context;
    }

    private static async IAsyncEnumerable<SseItem<T>> idle<T>([EnumeratorCancellation] CancellationToken token = default)
    {
        await Task.Delay(Timeout.Infinite, token);
        yield break;
    }

    private static async IAsyncEnumerable<SseItem<string>> ignoresTheToken(TaskCompletionSource release)
    {
        await release.Task;
        yield return new SseItem<string>("late");
    }

    public static class KeepAliveMisuse
    {
        [StreamResponse(StreamFormat.NdJson, KeepAliveSeconds = 10)]
        public static IAsyncEnumerable<PriceTick> NdJson() => throw new NotSupportedException();
    }

    private class TimedWritesStream : MemoryStream
    {
        private readonly List<(TimeSpan At, string Text)> _writes = [];
        private readonly Stopwatch _watch = Stopwatch.StartNew();

        public IReadOnlyList<(TimeSpan At, string Text)> Writes
        {
            get
            {
                lock (_writes) return _writes.ToArray();
            }
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            lock (_writes) _writes.Add((_watch.Elapsed, Encoding.UTF8.GetString(buffer.Span)));
            return ValueTask.CompletedTask;
        }

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            return WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
        }

        public override void Write(byte[] buffer, int offset, int count)
        {
            lock (_writes) _writes.Add((_watch.Elapsed, Encoding.UTF8.GetString(buffer, offset, count)));
        }
    }
}
