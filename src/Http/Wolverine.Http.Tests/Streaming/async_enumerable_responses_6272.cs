using System.Text.Json;
using Alba;
using Microsoft.AspNetCore.Http.Metadata;
using Shouldly;
using WolverineWebApi.Streaming;

namespace Wolverine.Http.Tests.Streaming;

// GH-6272: an IAsyncEnumerable<T> response marked [StreamResponse], as NDJSON, a JSON array or Server-Sent Events
public class async_enumerable_responses_6272 : IntegrationContext
{
    public async_enumerable_responses_6272(AppFixture fixture) : base(fixture)
    {
    }

    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    #region sample_testing_an_ndjson_stream
    [Fact]
    public async Task stream_newline_delimited_json()
    {
        var result = await Scenario(x =>
        {
            x.Get.Url("/stream/ticks?count=3");
            x.ContentTypeShouldBe("application/x-ndjson");
        });

        var lines = (await result.ReadAsTextAsync())
            .Split('\n', StringSplitOptions.RemoveEmptyEntries);

        lines.Select(x => JsonSerializer.Deserialize<PriceTick>(x, Web)!.Price)
            .ShouldBe([100m, 101m, 102m]);
    }
    #endregion

    [Fact]
    public async Task stream_a_json_array()
    {
        var result = await Scenario(x =>
        {
            x.Get.Url("/stream/ticks/array?count=3");
            x.ContentTypeShouldBe("application/json; charset=utf-8");
        });

        var ticks = await result.ReadAsJsonAsync<PriceTick[]>();
        ticks!.Select(x => x.Price).ShouldBe([100m, 101m, 102m]);
    }

    [Fact]
    public async Task stream_sse_items_as_server_sent_events()
    {
        var result = await Scenario(x =>
        {
            x.Get.Url("/stream/ticks/sse?count=2");
            x.ContentTypeShouldBe("text/event-stream");
        });

        var text = await result.ReadAsTextAsync();
        text.ShouldContain("event: tick");
        text.ShouldContain("id: 100");
        text.ShouldContain("id: 101");
        text.ShouldContain("data: {");
        text.ShouldContain("CRTR");
    }

    [Fact]
    public async Task stream_plain_items_as_server_sent_events()
    {
        var result = await Scenario(x =>
        {
            x.Get.Url("/stream/ticks/sse-plain?count=2");
            x.ContentTypeShouldBe("text/event-stream");
        });

        var events = (await result.ReadAsTextAsync()).Split("\n\n", StringSplitOptions.RemoveEmptyEntries);
        events.Length.ShouldBe(2);
        events.ShouldAllBe(x => x.StartsWith("data: {"));
    }

    [Fact]
    public async Task the_request_being_aborted_stops_the_enumeration()
    {
        using var aborted = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));

        // Without the cancellation this endpoint never finishes
        var result = await Scenario(x =>
        {
            x.Get.Url("/stream/forever");
            x.ConfigureHttpContext(c => c.RequestAborted = aborted.Token);
        });

        var lines = (await result.ReadAsTextAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        lines.ShouldNotBeEmpty();
    }

    [Fact]
    public async Task the_endpoint_transaction_commits_before_the_first_item()
    {
        var result = await Scenario(x =>
        {
            x.Post.Url("/stream/after-commit/" + Guid.NewGuid());
        });

        (await result.ReadAsTextAsync()).Trim().ShouldBe("\"committed\"");
    }

    [Fact]
    public async Task a_null_stream_is_a_404()
    {
        await Scenario(x =>
        {
            x.Get.Url("/stream/nothing");
            x.StatusCodeShouldBe(404);
        });
    }

    [Theory]
    [InlineData("/stream/ticks", "application/x-ndjson", typeof(PriceTick))]
    [InlineData("/stream/ticks/array", "application/json", typeof(PriceTick[]))]
    [InlineData("/stream/ticks/sse", "text/event-stream", typeof(PriceTick))]
    [InlineData("/stream/ticks/sse-plain", "text/event-stream", typeof(PriceTick))]
    public void open_api_describes_the_item_type_and_the_content_type(string route, string contentType, Type type)
    {
        var produces = EndpointFor(route).Metadata.GetOrderedMetadata<IProducesResponseTypeMetadata>()
            .Where(x => x.StatusCode == 200).ToArray();

        produces.ShouldContain(x => x.Type == type && x.ContentTypes.Contains(contentType));
    }
}
