using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Grpc.Tests.GrpcEntryPoints.Generated;
using Xunit;

namespace Wolverine.Grpc.Tests.GrpcDirectMapping;

// GH-7030: a concrete service over a proto-generated base class is mapped as it is. There is no generated class that
// could call its Validate, so the start says so
public class hooks_on_a_directly_mapped_service_7030
{
    [Fact]
    public async Task a_warning_names_the_hooks_that_never_run()
    {
        var warnings = new CapturedWarnings();

        var builder = WebApplication.CreateBuilder([]);
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders().AddProvider(warnings);
        builder.Host.UseWolverine(opts => opts.ApplicationAssembly = GetType().Assembly);
        builder.Services.AddGrpc();
        builder.Services.AddWolverineGrpc();

        await using var app = builder.Build();
        app.UseRouting();
        app.MapWolverineGrpcServices();
        await app.StartAsync(TestContext.Current.CancellationToken);

        using var channel = GrpcChannel.ForAddress("http://localhost",
            new GrpcChannelOptions { HttpHandler = app.GetTestServer().CreateHandler() });
        var reply = await new EntryPointsTest.EntryPointsTestClient(channel).LoadAsync(new EntryPointRequest(),
            cancellationToken: TestContext.Current.CancellationToken);

        reply.Message.ShouldBe("loaded");

        var warning = warnings.Messages.Where(x => x.Contains(nameof(DirectlyMappedGrpcService))).ShouldHaveSingleItem();
        warning.ShouldContain("Before, Finish");
    }

    [Fact]
    public void rpc_methods_and_ignored_methods_are_not_hooks()
    {
        WolverineGrpcExtensions.FindIgnoredHooks(typeof(DirectlyMappedGrpcService)).Select(x => x.Name)
            .ShouldBe([nameof(DirectlyMappedGrpcService.Before), nameof(DirectlyMappedGrpcService.Finish)]);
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

// The proto service has RPCs called Authorize, Validate, Load and After, which are no hooks
public class DirectlyMappedGrpcService : EntryPointsTest.EntryPointsTestBase
{
    public static Status? Before(EntryPointRequest request)
        => new Status(StatusCode.InvalidArgument, "always refused");

    [WolverineAfter]
    public static void Finish()
    {
    }

    [WolverineBefore(MiddlewareScoping.MessageHandlers)]
    public static void OnlyForMessages()
    {
    }

    [WolverineIgnore]
    public static void PostProcess()
    {
    }

    public override Task<EntryPointReply> Load(EntryPointRequest request, ServerCallContext context)
        => Task.FromResult(new EntryPointReply { Message = "loaded" });
}
