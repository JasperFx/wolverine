using Grpc.Core;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Xunit;

namespace Wolverine.Grpc.Tests;

// GH-7054. A client that cancels a server stream, which is how such a stream normally ends, made the interceptor log a
// warning with the whole stack trace ("Mapped System.OperationCanceledException thrown by ... to gRPC status
// Cancelled"). A service with many clients that come and go filled its log with them. That end is now logged at Debug,
// without the exception; a cancellation the caller did not ask for is still a warning
public class a_client_that_closes_its_own_stream_7054
{
    private readonly CapturingLogger _logger = new();

    private WolverineGrpcExceptionInterceptor theInterceptor() => new(_logger, new WolverineGrpcOptions());

    [Fact]
    public async Task the_end_of_a_stream_the_client_cancelled_is_logged_at_debug_without_the_exception()
    {
        using var callerGone = new CancellationTokenSource();
        await callerGone.CancelAsync();
        var context = new FakeServerCallContext(callerGone.Token);

        var ex = await Should.ThrowAsync<RpcException>(() => theInterceptor().ServerStreamingServerHandler<string, string>(
            "request", null!, context, (_, _, c) => throw new OperationCanceledException(c.CancellationToken)));

        ex.StatusCode.ShouldBe(StatusCode.Cancelled);

        var entry = _logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Debug);
        entry.Exception.ShouldBeNull();
    }

    [Fact]
    public async Task the_end_of_a_bidirectional_stream_the_client_cancelled_is_logged_the_same_way()
    {
        using var callerGone = new CancellationTokenSource();
        await callerGone.CancelAsync();
        var context = new FakeServerCallContext(callerGone.Token);

        var ex = await Should.ThrowAsync<RpcException>(() => theInterceptor().DuplexStreamingServerHandler<string, string>(
            null!, null!, context, (_, _, c) => throw new OperationCanceledException(c.CancellationToken)));

        ex.StatusCode.ShouldBe(StatusCode.Cancelled);

        var entry = _logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Debug);
        entry.Exception.ShouldBeNull();
    }

    [Fact]
    public async Task a_cancellation_the_caller_did_not_ask_for_is_still_a_warning()
    {
        // The call is still open: something inside the handler gave up
        var context = new FakeServerCallContext(CancellationToken.None);

        var ex = await Should.ThrowAsync<RpcException>(() => theInterceptor().ServerStreamingServerHandler<string, string>(
            "request", null!, context, (_, _, _) => throw new OperationCanceledException()));

        ex.StatusCode.ShouldBe(StatusCode.Cancelled);

        var entry = _logger.Entries.ShouldHaveSingleItem();
        entry.Level.ShouldBe(LogLevel.Warning);
        entry.Exception.ShouldBeOfType<OperationCanceledException>();
    }

    private sealed class CapturingLogger : ILogger<WolverineGrpcExceptionInterceptor>
    {
        public List<(LogLevel Level, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, exception));
    }

    private sealed class FakeServerCallContext : ServerCallContext
    {
        private readonly CancellationToken _token;
        private readonly Dictionary<object, object> _userState = new();

        public FakeServerCallContext(CancellationToken token)
        {
            _token = token;

            // What grpc-dotnet puts there, which GetHttpContext() reads: the interceptor asks its services for status
            // detail providers
            _userState["__HttpContext"] = new DefaultHttpContext
            {
                RequestServices = new ServiceCollection().BuildServiceProvider()
            };
        }

        protected override string MethodCore => "/spike07.DriverTerminal/Bell";
        protected override string HostCore => "localhost";
        protected override string PeerCore => "ipv4:127.0.0.1:5000";
        protected override DateTime DeadlineCore => DateTime.MaxValue;
        protected override Metadata RequestHeadersCore { get; } = new();
        protected override CancellationToken CancellationTokenCore => _token;
        protected override Metadata ResponseTrailersCore { get; } = new();
        protected override Status StatusCore { get; set; }
        protected override WriteOptions? WriteOptionsCore { get; set; }
        protected override AuthContext AuthContextCore { get; } = new(null, new Dictionary<string, List<AuthProperty>>());
        protected override IDictionary<object, object> UserStateCore => _userState;

        protected override ContextPropagationToken CreatePropagationTokenCore(ContextPropagationOptions? options) =>
            throw new NotSupportedException();

        protected override Task WriteResponseHeadersAsyncCore(Metadata responseHeaders) => Task.CompletedTask;
    }
}
