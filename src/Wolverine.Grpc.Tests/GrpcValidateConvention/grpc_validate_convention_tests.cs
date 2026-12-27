using Grpc.Core;
using Shouldly;
using Wolverine.Grpc.Tests.GrpcValidateConvention.Generated;
using Xunit;

namespace Wolverine.Grpc.Tests.GrpcValidateConvention;

/// <summary>
///     End-to-end tests for the proto-first <c>Validate → Status?</c> short-circuit
///     convention. Verifies that a static <c>Validate</c> method returning a non-null
///     <see cref="Status"/> throws <see cref="RpcException"/> before the Wolverine
///     handler runs, and that null-returning validate passes through to the handler.
/// </summary>
public class grpc_validate_convention_tests : IClassFixture<ValidateConventionFixture>
{
    private readonly ValidateConventionFixture _fixture;

    public grpc_validate_convention_tests(ValidateConventionFixture fixture)
    {
        _fixture = fixture;
        _fixture.Sink.Clear();
    }

    [Fact]
    public async Task valid_request_passes_through_to_handler()
    {
        var reply = await _fixture.CreateClient().GreetAsync(new ValidateGreetRequest { Name = "Erik" }, cancellationToken: TestContext.Current.CancellationToken);

        reply.Message.ShouldBe("Hello, Erik");
        _fixture.Sink.Contains(ValidateGreetHandler.Marker).ShouldBeTrue(
            "handler must run when Validate returns null");
    }

    [Fact]
    public async Task empty_name_is_short_circuited_with_invalid_argument()
    {
        var ex = await Should.ThrowAsync<RpcException>(
            async () => await _fixture.CreateClient().GreetAsync(new ValidateGreetRequest { Name = "" }));

        ex.StatusCode.ShouldBe(StatusCode.InvalidArgument);
        ex.Status.Detail.ShouldBe("Name is required");
    }

    [Fact]
    public async Task blank_name_is_short_circuited_with_invalid_argument()
    {
        var ex = await Should.ThrowAsync<RpcException>(
            async () => await _fixture.CreateClient().GreetAsync(new ValidateGreetRequest { Name = "   " }));

        ex.StatusCode.ShouldBe(StatusCode.InvalidArgument);
    }

    [Fact]
    public async Task forbidden_prefix_is_short_circuited_with_permission_denied()
    {
        var ex = await Should.ThrowAsync<RpcException>(
            async () => await _fixture.CreateClient().GreetAsync(new ValidateGreetRequest { Name = "forbidden:bob" }));

        ex.StatusCode.ShouldBe(StatusCode.PermissionDenied);
        ex.Status.Detail.ShouldBe("Name prefix is not allowed");
    }

    [Fact]
    public async Task handler_does_not_run_when_validate_rejects()
    {
        await Should.ThrowAsync<RpcException>(
            async () => await _fixture.CreateClient().GreetAsync(new ValidateGreetRequest { Name = "" }));

        _fixture.Sink.Contains(ValidateGreetHandler.Marker).ShouldBeFalse(
            "handler must NOT run when Validate returns a non-null Status");
    }

    [Fact]
    public async Task validate_returning_null_does_not_pollute_sink_from_handler_invocation()
    {
        _fixture.Sink.Clear();
        await _fixture.CreateClient().GreetAsync(new ValidateGreetRequest { Name = "Alice" }, cancellationToken: TestContext.Current.CancellationToken);

        _fixture.Sink.CountOf(ValidateGreetHandler.Marker).ShouldBe(1,
            "handler runs exactly once per valid call");
    }

    // GH-7028. Every Validate of the stub ran in front of every RPC, on a blank request of the type it takes
    [Fact]
    public async Task validate_does_not_run_for_an_rpc_with_another_request_type()
    {
        var reply = await _fixture.CreateClient().WaveAsync(new ValidateWaveRequest { Name = "Erik" }, cancellationToken: TestContext.Current.CancellationToken);

        reply.Message.ShouldBe("Erik waves");
        _fixture.Sink.Contains(ValidateGreeterStub.PartMarker).ShouldBeFalse();
    }

    [Fact]
    public async Task each_rpc_gets_the_validate_for_its_own_request_type()
    {
        var client = _fixture.CreateClient();

        var reply = await client.PartAsync(new ValidatePartRequest { Name = "Erik" }, cancellationToken: TestContext.Current.CancellationToken);
        reply.Message.ShouldBe("Goodbye, Erik");
        _fixture.Sink.CountOf(ValidateGreeterStub.PartMarker).ShouldBe(1);

        var ex = await Should.ThrowAsync<RpcException>(async () => await client.PartAsync(new ValidatePartRequest { Name = "nobody" }));
        ex.StatusCode.ShouldBe(StatusCode.NotFound);
    }

    [Fact]
    public async Task a_hook_that_needs_what_another_hook_returned_runs_only_with_it()
    {
        var client = _fixture.CreateClient();

        await client.WaveAsync(new ValidateWaveRequest { Name = "Erik" }, cancellationToken: TestContext.Current.CancellationToken);
        _fixture.Sink.CountOf("wave from Erik").ShouldBe(1);
        _fixture.Sink.CountOf("before the wave from Erik").ShouldBe(1);

        _fixture.Sink.Clear();
        await client.GreetAsync(new ValidateGreetRequest { Name = "Erik" }, cancellationToken: TestContext.Current.CancellationToken);
        _fixture.Sink.CountOf("wave from ").ShouldBe(0);
    }

    // The app didn't start: the hook counted as the source of the value that it needs itself
    [Fact]
    public async Task a_hook_that_takes_and_returns_the_same_type_is_no_source_of_it()
    {
        var reply = await _fixture.CreateClient().GreetAsync(new ValidateGreetRequest { Name = "Erik" }, cancellationToken: TestContext.Current.CancellationToken);

        reply.Message.ShouldBe("Hello, Erik");
        _fixture.Sink.Contains(ValidateGreeterStub.NormalizeMarker).ShouldBeFalse();
    }

    [Fact]
    public async Task a_hook_that_returns_the_call_context_leaves_the_hooks_of_other_rpcs_alone()
    {
        await _fixture.CreateClient().GreetAsync(new ValidateGreetRequest { Name = "Erik" }, cancellationToken: TestContext.Current.CancellationToken);

        _fixture.Sink.CountOf("called with Greet").ShouldBe(1);
    }

    // The Load of another RPC returns this request type, which doesn't rule out the Validate of this one
    [Fact]
    public async Task a_hook_that_returns_a_request_type_leaves_the_validate_of_that_rpc_alone()
    {
        var ex = await Should.ThrowAsync<RpcException>(async () =>
            await _fixture.CreateClient().GreetAsync(new ValidateGreetRequest(), cancellationToken: TestContext.Current.CancellationToken));

        ex.StatusCode.ShouldBe(StatusCode.InvalidArgument);
    }
}
