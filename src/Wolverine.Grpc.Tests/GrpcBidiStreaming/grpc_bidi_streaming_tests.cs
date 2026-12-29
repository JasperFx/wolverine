using Grpc.Core;
using JasperFx;
using JasperFx.CodeGeneration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine.Grpc.Tests.GrpcBidiStreaming.Generated;
using Xunit;

namespace Wolverine.Grpc.Tests.GrpcBidiStreaming;

/// <summary>
///     End-to-end tests for the proto-first bidirectional-streaming generated wrapper.
///     Verifies that the generated code correctly loops each inbound <see cref="EchoRequest"/>
///     through <c>IMessageBus.StreamAsync</c> and writes all yielded <see cref="EchoReply"/>
///     messages back to the client.
/// </summary>
public class grpc_bidi_streaming_tests : IClassFixture<BidiStreamingFixture>
{
    private readonly BidiStreamingFixture _fixture;

    public grpc_bidi_streaming_tests(BidiStreamingFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task single_request_yields_the_expected_number_of_replies()
    {
        using var call = _fixture.CreateClient().Echo(cancellationToken: TestContext.Current.CancellationToken);
        await call.RequestStream.WriteAsync(new EchoRequest { Text = "ping", RepeatCount = 3 }, TestContext.Current.CancellationToken);
        await call.RequestStream.CompleteAsync();

        var replies = new List<string>();
        await foreach (var reply in call.ResponseStream.ReadAllAsync(cancellationToken: TestContext.Current.CancellationToken))
            replies.Add(reply.Text);

        replies.ShouldBe(["ping", "ping", "ping"]);
    }

    [Fact]
    public async Task multiple_requests_each_produce_their_own_replies()
    {
        using var call = _fixture.CreateClient().Echo(cancellationToken: TestContext.Current.CancellationToken);

        await call.RequestStream.WriteAsync(new EchoRequest { Text = "a", RepeatCount = 2 }, TestContext.Current.CancellationToken);
        await call.RequestStream.WriteAsync(new EchoRequest { Text = "b", RepeatCount = 1 }, TestContext.Current.CancellationToken);
        await call.RequestStream.WriteAsync(new EchoRequest { Text = "c", RepeatCount = 3 }, TestContext.Current.CancellationToken);
        await call.RequestStream.CompleteAsync();

        var replies = new List<string>();
        await foreach (var reply in call.ResponseStream.ReadAllAsync(cancellationToken: TestContext.Current.CancellationToken))
            replies.Add(reply.Text);

        replies.ShouldBe(["a", "a", "b", "c", "c", "c"]);
    }

    [Fact]
    public async Task zero_requests_produces_zero_replies()
    {
        using var call = _fixture.CreateClient().Echo(cancellationToken: TestContext.Current.CancellationToken);
        await call.RequestStream.CompleteAsync();

        var replies = new List<EchoReply>();
        await foreach (var reply in call.ResponseStream.ReadAllAsync(cancellationToken: TestContext.Current.CancellationToken))
            replies.Add(reply);

        replies.ShouldBeEmpty();
    }

    [Fact]
    public async Task request_with_zero_repeat_count_produces_no_replies()
    {
        using var call = _fixture.CreateClient().Echo(cancellationToken: TestContext.Current.CancellationToken);
        await call.RequestStream.WriteAsync(new EchoRequest { Text = "nothing", RepeatCount = 0 }, TestContext.Current.CancellationToken);
        await call.RequestStream.CompleteAsync();

        var replies = new List<EchoReply>();
        await foreach (var reply in call.ResponseStream.ReadAllAsync(cancellationToken: TestContext.Current.CancellationToken))
            replies.Add(reply);

        replies.ShouldBeEmpty();
    }

    [Fact]
    public void bidi_method_is_classified_as_bidirectional_streaming_by_the_chain()
    {
        var graph = _fixture.Services.GetRequiredService<GrpcGraph>();
        var chain = graph.Chains.Single(c => c.StubType == typeof(BidiEchoStub));

        chain.BidirectionalStreamingMethods.Count.ShouldBe(1);
        chain.BidirectionalStreamingMethods[0].Name.ShouldBe("Echo");
        chain.UnaryMethods.ShouldBeEmpty();
        chain.ServerStreamingMethods.ShouldBeEmpty();
    }

    // As in the other three kinds of call. The first request is answered in full before the second one fails, and the
    // second fails before or after an item of its own
    [Theory]
    [InlineData("not found", 0, StatusCode.NotFound, "There is no such item")]
    [InlineData("not found", 2, StatusCode.NotFound, "There is no such item")]
    [InlineData("mapped by the application", 0, StatusCode.ResourceExhausted, "The echo is full")]
    [InlineData("mapped by the application", 2, StatusCode.ResourceExhausted, "The echo is full")]
    [InlineData("a status of its own", 2, StatusCode.DataLoss, "The echo is lost")]
    public async Task an_exception_reaches_the_client_as_its_status_after_the_items(string text, int repeatCount,
        StatusCode expected, string detail)
    {
        using var call = _fixture.CreateClient().Echo(cancellationToken: TestContext.Current.CancellationToken);
        await call.RequestStream.WriteAsync(new EchoRequest { Text = "ping", RepeatCount = 1 }, TestContext.Current.CancellationToken);
        await call.RequestStream.WriteAsync(new EchoRequest { Text = text, RepeatCount = repeatCount }, TestContext.Current.CancellationToken);
        await call.RequestStream.CompleteAsync();

        var replies = new List<string>();
        var ex = await Should.ThrowAsync<RpcException>(async () =>
        {
            await foreach (var reply in call.ResponseStream.ReadAllAsync(cancellationToken: TestContext.Current.CancellationToken))
                replies.Add(reply.Text);
        });

        ex.StatusCode.ShouldBe(expected);
        ex.Status.Detail.ShouldBe(detail);
        replies.ShouldBe(["ping", .. Enumerable.Repeat(text, repeatCount)]);
    }
}

public class grpc_bidi_discovery_tests
{
    [Fact]
    public void classifies_bidi_method_as_bidirectional_streaming()
    {
        var classified = GrpcServiceChain.DiscoverSupportedMethods(typeof(BidiEchoTest.BidiEchoTestBase))
            .ToDictionary(m => m.Method.Name, m => m.Kind);

        classified["Echo"].ShouldBe(GrpcMethodKind.BidirectionalStreaming);
    }

    [Fact]
    public void classifies_client_streaming_method_correctly()
    {
        var classified = GrpcServiceChain.DiscoverSupportedMethods(typeof(ClientStreamTest.ClientStreamTestBase))
            .ToDictionary(m => m.Method.Name, m => m.Kind);

        classified["Collect"].ShouldBe(GrpcMethodKind.ClientStreaming);
    }
}

/// <summary>
///     Client-streaming stubs were rejected at chain construction with <see cref="NotSupportedException"/>
///     until the <c>IMessageBus.StreamAsync</c> adapter path existed. These tests pin the
///     inverted contract: construction succeeds and the RPC is classified onto
///     <see cref="GrpcServiceChain.ClientStreamingMethods"/>. The end-to-end wire behavior lives in
///     <c>GrpcClientStreaming/grpc_client_streaming_tests</c>.
/// </summary>
[Collection("GrpcSerialTests")]
public class grpc_client_streaming_chain_construction_tests
{
    [Fact]
    public async Task stub_with_client_streaming_method_builds_a_chain_with_the_method_classified()
    {
        DynamicCodeBuilder.WithinCodegenCommand = true;
        try
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts => opts.ApplicationAssembly = typeof(BidiEchoStub).Assembly)
                .ConfigureServices(services => services.AddWolverineGrpc())
                .StartAsync(cancellationToken: TestContext.Current.CancellationToken);

            var graph = host.Services.GetRequiredService<GrpcGraph>();

            var chain = new GrpcServiceChain(typeof(ClientStreamingOnlyStub), graph);

            chain.ClientStreamingMethods.Count.ShouldBe(1);
            chain.ClientStreamingMethods[0].Name.ShouldBe("Collect");
            chain.UnaryMethods.ShouldBeEmpty();
            chain.ServerStreamingMethods.ShouldBeEmpty();
            chain.BidirectionalStreamingMethods.ShouldBeEmpty();
        }
        finally
        {
            DynamicCodeBuilder.WithinCodegenCommand = false;
        }
    }
}

// Internal so GetExportedTypes() skips it — it must never land in the proto-first
// discovery scan and change what the BidiStreamingFixture that shares this assembly maps.
internal abstract class ClientStreamingOnlyStub : ClientStreamTest.ClientStreamTestBase;
