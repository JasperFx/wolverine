using System.ComponentModel;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Grpc.Tests.GrpcStubOverrides.Generated;
using Xunit;

namespace Wolverine.Grpc.Tests.GrpcStubOverrides;

// GH-7029: the generated class overrides every RPC, so an RPC method written on a proto-first stub never runs
public class overrides_on_a_proto_first_stub_7029 : IAsyncLifetime
{
    private readonly CapturedWarnings _warnings = new();
    private WebApplication _app = null!;
    private GrpcChannel _channel = null!;

    public async ValueTask InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(_warnings);
        builder.Host.UseWolverine(opts => opts.ApplicationAssembly = GetType().Assembly);
        builder.Services.AddGrpc();
        builder.Services.AddWolverineGrpc();

        _app = builder.Build();
        _app.UseRouting();
        _app.MapWolverineGrpcServices();
        await _app.StartAsync();

        _channel = GrpcChannel.ForAddress("http://localhost",
            new GrpcChannelOptions { HttpHandler = _app.GetTestServer().CreateHandler() });
    }

    public async ValueTask DisposeAsync()
    {
        _channel.Dispose();
        await _app.StopAsync();
        await _app.DisposeAsync();
    }

    [Fact]
    public async Task the_handler_answers_and_a_warning_names_the_method_that_never_runs()
    {
        var client = new StubOverrideTest.StubOverrideTestClient(_channel);

        var reply = await client.WithBodyAsync(new StubOverrideRequest(),
            cancellationToken: TestContext.Current.CancellationToken);

        reply.AnsweredBy.ShouldBe("handler");

        var warning = _warnings.Messages.Where(x => x.Contains(nameof(StubOverrideStub))).ShouldHaveSingleItem();
        warning.ShouldContain(nameof(StubOverrideStub.WithBody));

        // An abstract override has no code to lose, and the RPC that isn't overridden is fine
        warning.ShouldNotContain(nameof(StubOverrideStub.AttributesOnly));
        warning.ShouldNotContain(nameof(StubOverrideStub.NotOverridden));
    }

    [Fact]
    public void attributes_on_an_override_reach_the_endpoint()
    {
        descriptionOf(nameof(StubOverrideStub.WithBody)).ShouldBe("with a body");
        descriptionOf(nameof(StubOverrideStub.AttributesOnly)).ShouldBe("abstract");
    }

    private string? descriptionOf(string rpc)
    {
        return ((IEndpointRouteBuilder)_app).DataSources.SelectMany(x => x.Endpoints)
            .Single(x => x.Metadata.GetMetadata<global::Grpc.AspNetCore.Server.GrpcMethodMetadata>() is { } grpc &&
                         grpc.Method.ServiceName.EndsWith(nameof(StubOverrideTest)) && grpc.Method.Name == rpc)
            .Metadata.GetMetadata<DescriptionAttribute>()?.Description;
    }

    private class CapturedWarnings : ILoggerProvider, ILogger
    {
        private readonly List<string> _messages = [];

        public string[] Messages
        {
            get
            {
                lock (_messages) return _messages.ToArray();
            }
        }

        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel == LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            lock (_messages) _messages.Add(formatter(state, exception));
        }

        public void Dispose()
        {
        }
    }
}

[WolverineGrpcService]
public abstract class StubOverrideStub : StubOverrideTest.StubOverrideTestBase
{
    [Description("with a body")]
    public override Task<StubOverrideReply> WithBody(StubOverrideRequest request, ServerCallContext context)
        => Task.FromResult(new StubOverrideReply { AnsweredBy = "stub" });

    [Description("abstract")]
    public abstract override Task<StubOverrideReply> AttributesOnly(StubOverrideRequest request,
        ServerCallContext context);
}

public static class StubOverrideHandler
{
    public static StubOverrideReply Handle(StubOverrideRequest request) => new() { AnsweredBy = "handler" };
}
