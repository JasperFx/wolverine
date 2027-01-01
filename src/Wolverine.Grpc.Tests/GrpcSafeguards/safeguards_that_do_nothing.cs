using System.ServiceModel;
using Grpc.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ProtoBuf;
using ProtoBuf.Grpc;
using ProtoBuf.Grpc.Server;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Grpc.Tests.GrpcSafeguards.Generated;
using Xunit;

namespace Wolverine.Grpc.Tests.GrpcSafeguards;

// A Validate, a [Deduplicated] or an AssertExists() can't work on every shape of gRPC service. Where it can't, the start
// says so
public class safeguards_that_do_nothing(safeguards_that_do_nothing.Applications apps)
    : IClassFixture<safeguards_that_do_nothing.Applications>
{
    private static string[] warningsOf<T>(string[] warnings) => warningsOf(typeof(T).Name, warnings);

    private static string[] warningsOf(string about, string[] warnings)
        => warnings.Where(x => x.Contains(about)).ToArray();

    [Fact]
    public void hooks_of_a_hand_written_service_that_take_a_service()
    {
        var warning = warningsOf<SkippedHooksGrpcService>(apps.Plain).ShouldHaveSingleItem();

        warning.ShouldContain($"{nameof(SkippedHooksGrpcService.LoadAsync)}, {nameof(SkippedHooksGrpcService.Validate)} on");
        warning.ShouldNotContain(nameof(SkippedHooksGrpcService.Before));
        warning.ShouldNotContain(nameof(SkippedHooksGrpcService.Authorize));
    }

    [Fact]
    public void hooks_of_a_handler_class_that_are_meant_for_a_generated_service()
    {
        var warning = warningsOf(nameof(SafeguardHandler), apps.Plain).ShouldHaveSingleItem();

        warning.ShouldContain($"{nameof(SafeguardHandler.Before)}, {nameof(SafeguardHandler.Validate)} of");

        // The handler's own pipeline calls this one
        warning.ShouldNotContain(nameof(SafeguardHandler.LoadAsync));
    }

    [Fact]
    public void hooks_of_a_handler_class_behind_a_client_streaming_method()
    {
        var warning = warningsOf(nameof(SafeguardStreamHandler), apps.Plain).ShouldHaveSingleItem();

        warning.ShouldContain($"{nameof(SafeguardStreamHandler.Before)} of");
    }

    [Fact]
    public void hooks_of_a_proto_first_stub_for_a_request_that_the_client_streams()
    {
        var warning = warningsOf<DeduplicatedOverrideStub>(apps.Plain).Where(x => x.Contains("never calls")).ShouldHaveSingleItem();

        warning.ShouldContain($"never calls {nameof(DeduplicatedOverrideStub.Validate)} on");
    }

    [Fact]
    public void deduplicated_on_a_method_of_a_hand_written_service()
    {
        var warning = warningsOf<SkippedDeduplicationGrpcService>(apps.Plain).ShouldHaveSingleItem();

        warning.ShouldContain($"[Deduplicated] does nothing on {nameof(ISkippedDeduplication.OnTheClass)} of");
        warning.ShouldContain(nameof(ISkippedDeduplication));
    }

    [Fact]
    public void deduplicated_on_an_override_of_a_proto_first_stub()
    {
        var warning = warningsOf<DeduplicatedOverrideStub>(apps.Plain).Where(x => x.Contains("[Deduplicated]")).ShouldHaveSingleItem();

        warning.ShouldContain($"[Deduplicated] does nothing on {nameof(DeduplicatedOverrideStub.Attributed)} of");
    }

    [Fact]
    public void deduplicated_with_other_settings_than_the_ones_that_apply()
    {
        // The same settings twice are no loss
        var stub = warningsOf<DeduplicatedSettingsStub>(apps.Plain).ShouldHaveSingleItem();
        stub.ShouldContain($"settings of [Deduplicated] on {nameof(DeduplicatedSettingsStub.Stricter)} of");

        var handWritten = warningsOf<DeduplicatedSettingsGrpcService>(apps.Plain).ShouldHaveSingleItem();
        handWritten.ShouldContain(
            $"settings of [Deduplicated] on {nameof(IDeduplicatedSettings.OtherKey)}, {nameof(IDeduplicatedSettings.OtherLease)}, {nameof(IDeduplicatedSettings.OtherWindow)}, {nameof(IDeduplicatedSettings.Stricter)} of");
    }

    [Fact]
    public void deduplicated_on_a_class_that_is_mapped_as_it_is()
    {
        var warning = warningsOf<MappedSafeguardGrpcService>(apps.Plain).ShouldHaveSingleItem();

        warning.ShouldContain($"(the class, {nameof(MappedSafeguardGrpcService.Attributed)})");
    }

    [Fact]
    public void assert_exists_on_methods_without_tenant_detection()
    {
        var handWritten = warningsOf<SkippedTenantGrpcService>(apps.AssertingTenants).ShouldHaveSingleItem();
        handWritten.ShouldContain($"{nameof(ISkippedTenant.Stream)}, {nameof(ISkippedTenant.WithoutContext)} of");

        var codeFirst = warningsOf<IGeneratedSafeguards>(apps.AssertingTenants).ShouldHaveSingleItem();
        codeFirst.ShouldContain($"{nameof(IGeneratedSafeguards.Stream)} of");

        var mapped = warningsOf<MappedSafeguardGrpcService>(apps.AssertingTenants);
        mapped.ShouldContain(x => x.Contains("AssertExists()"));

        // Every RPC of a stub has a context
        warningsOf<DeduplicatedOverrideStub>(apps.AssertingTenants).ShouldNotContain(x => x.Contains("AssertExists()"));
    }

    [Fact]
    public void assert_exists_without_a_way_to_find_the_tenant()
    {
        var warning = warningsOf("AssertExists()", apps.AssertingWithoutDetection).ShouldHaveSingleItem();

        warning.ShouldContain("does nothing");

        // And nothing about tenants where nobody asked for one
        warningsOf("AssertExists()", apps.Plain).ShouldBeEmpty();
    }

    // The warnings of three applications over the same services
    public class Applications : IAsyncLifetime
    {
        public string[] Plain { get; private set; } = [];
        public string[] AssertingTenants { get; private set; } = [];
        public string[] AssertingWithoutDetection { get; private set; } = [];

        public async ValueTask InitializeAsync()
        {
            Plain = await mapAsync(_ => { });
            AssertingTenants = await mapAsync(options =>
            {
                options.TenantId.IsRequestHeaderValue("tenant-id");
                options.TenantId.AssertExists();
            });
            AssertingWithoutDetection = await mapAsync(options => options.TenantId.AssertExists());
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private static async Task<string[]> mapAsync(Action<WolverineGrpcOptions> configure)
        {
            var warnings = new CapturedWarnings();

            var builder = WebApplication.CreateBuilder([]);
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders().AddProvider(warnings);
            builder.Host.UseWolverine(opts => opts.ApplicationAssembly = typeof(safeguards_that_do_nothing).Assembly);
            builder.Services.AddCodeFirstGrpc();
            builder.Services.AddWolverineGrpc(configure);

            // The warnings come while the services are mapped, so the application doesn't have to start
            await using var app = builder.Build();
            app.UseRouting();
            app.MapWolverineGrpcServices();

            return warnings.Messages;
        }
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

[ProtoContract]
public class SafeguardRequest;

[ProtoContract]
public class OtherSafeguardRequest;

[ProtoContract]
public class SafeguardReply;

public class SafeguardLookup;

[ServiceContract]
public interface ISkippedHooks
{
    Task<SafeguardReply> First(SafeguardRequest request, CallContext context = default);
    Task<SafeguardReply> Second(OtherSafeguardRequest request, CallContext context = default);
}

public class SkippedHooksGrpcService : ISkippedHooks
{
    // These two only take what the generated class has, the first for one of the two RPCs
    public static Status? Before(OtherSafeguardRequest request) => null;

    public static void Authorize(CallContext context)
    {
    }

    public static Status? Validate(SafeguardRequest request, SafeguardLookup lookup) => null;

    public static Task LoadAsync(SafeguardLookup lookup) => Task.CompletedTask;

    [WolverineIgnore]
    public static void Load(SafeguardLookup lookup)
    {
    }

    public Task<SafeguardReply> First(SafeguardRequest request, CallContext context = default)
        => Task.FromResult(new SafeguardReply());

    public Task<SafeguardReply> Second(OtherSafeguardRequest request, CallContext context = default)
        => Task.FromResult(new SafeguardReply());
}

[ServiceContract]
[WolverineGrpcService]
public interface IGeneratedSafeguards
{
    Task<SafeguardReply> Unary(SafeguardRequest request, CallContext context = default);
    IAsyncEnumerable<SafeguardReply> Stream(OtherSafeguardRequest request, CallContext context = default);
    Task<SafeguardReply> Collect(IAsyncEnumerable<SafeguardRequest> requests, CallContext context = default);
}

public static class SafeguardStreamHandler
{
    [WolverineBefore(MiddlewareScoping.Grpc)]
    public static void Before()
    {
    }

    public static async Task<SafeguardReply> Handle(IAsyncEnumerable<SafeguardRequest> requests)
    {
        await foreach (var _ in requests)
        {
        }

        return new SafeguardReply();
    }
}

public static class SafeguardHandler
{
    public static Status? Validate(SafeguardRequest request, SafeguardLookup lookup) => null;

    // Runs for the other RPC of the service, so it isn't left out
    public static Status? ValidateAsync(OtherSafeguardRequest request) => null;

    [WolverineBefore(MiddlewareScoping.Grpc)]
    public static void Before(SafeguardLookup lookup)
    {
    }

    public static Task LoadAsync(SafeguardRequest request, SafeguardLookup lookup) => Task.CompletedTask;

    public static SafeguardReply Handle(SafeguardRequest request) => new();

    public static async IAsyncEnumerable<SafeguardReply> Handle(OtherSafeguardRequest request)
    {
        await Task.Yield();
        yield return new SafeguardReply();
    }
}

[ServiceContract]
public interface ISkippedDeduplication
{
    Task<SafeguardReply> OnTheClass(SafeguardRequest request, CallContext context = default);

    [Deduplicated]
    Task<SafeguardReply> OnBoth(SafeguardRequest request, CallContext context = default);

    Task<SafeguardReply> Plain(SafeguardRequest request, CallContext context = default);
}

public class SkippedDeduplicationGrpcService : ISkippedDeduplication
{
    [Deduplicated]
    public Task<SafeguardReply> OnTheClass(SafeguardRequest request, CallContext context = default)
        => Task.FromResult(new SafeguardReply());

    [Deduplicated]
    public Task<SafeguardReply> OnBoth(SafeguardRequest request, CallContext context = default)
        => Task.FromResult(new SafeguardReply());

    public Task<SafeguardReply> Plain(SafeguardRequest request, CallContext context = default)
        => Task.FromResult(new SafeguardReply());
}

[ServiceContract]
public interface ISkippedTenant
{
    Task<SafeguardReply> Covered(SafeguardRequest request, CallContext context = default);
    Task<SafeguardReply> WithoutContext(SafeguardRequest request);
    IAsyncEnumerable<SafeguardReply> Stream(SafeguardRequest request, CallContext context = default);
}

public class SkippedTenantGrpcService : ISkippedTenant
{
    public Task<SafeguardReply> Covered(SafeguardRequest request, CallContext context = default)
        => Task.FromResult(new SafeguardReply());

    public Task<SafeguardReply> WithoutContext(SafeguardRequest request) => Task.FromResult(new SafeguardReply());

    public async IAsyncEnumerable<SafeguardReply> Stream(SafeguardRequest request, CallContext context = default)
    {
        await Task.Yield();
        yield return new SafeguardReply();
    }
}

[WolverineGrpcService]
public abstract class DeduplicatedOverrideStub : StubSafeguardTest.StubSafeguardTestBase
{
    [Deduplicated]
    public abstract override Task<ProtoSafeguardReply> Attributed(ProtoSafeguardRequest request,
        ServerCallContext context);

    public static Status? Validate(ProtoSafeguardItem item) => null;

    public static Status? Before(ProtoSafeguardRequest request, SafeguardLookup lookup) => null;
}

[WolverineGrpcService]
[Deduplicated(Required = false)]
public abstract class DeduplicatedSettingsStub : StubSettingsTest.StubSettingsTestBase
{
    [Deduplicated]
    public abstract override Task<ProtoSafeguardReply> Stricter(ProtoSafeguardRequest request, ServerCallContext context);

    [Deduplicated(Required = false)]
    public abstract override Task<ProtoSafeguardReply> Same(ProtoSafeguardRequest request, ServerCallContext context);
}

[ServiceContract]
public interface IDeduplicatedSettings
{
    [Deduplicated(Required = false)]
    Task<SafeguardReply> Stricter(SafeguardRequest request, CallContext context = default);

    [Deduplicated]
    Task<SafeguardReply> OtherKey(SafeguardRequest request, CallContext context = default);

    [Deduplicated(WindowInSeconds = 60)]
    Task<SafeguardReply> OtherWindow(SafeguardRequest request, CallContext context = default);

    [Deduplicated]
    Task<SafeguardReply> OtherLease(SafeguardRequest request, CallContext context = default);

    [Deduplicated("order-key", WindowInSeconds = 60, LeaseInSeconds = DeduplicatedAttribute.NoLease)]
    Task<SafeguardReply> Same(SafeguardRequest request, CallContext context = default);

    [Deduplicated]
    Task<SafeguardReply> OnTheContract(SafeguardRequest request, CallContext context = default);
}

public class DeduplicatedSettingsGrpcService : IDeduplicatedSettings
{
    private static readonly Task<SafeguardReply> _reply = Task.FromResult(new SafeguardReply());

    [Deduplicated]
    public Task<SafeguardReply> Stricter(SafeguardRequest request, CallContext context = default) => _reply;

    [Deduplicated("order-key")]
    public Task<SafeguardReply> OtherKey(SafeguardRequest request, CallContext context = default) => _reply;

    // A window that Wolverine would refuse, if it read it
    [Deduplicated(WindowInSeconds = -1)]
    public Task<SafeguardReply> OtherWindow(SafeguardRequest request, CallContext context = default) => _reply;

    [Deduplicated(LeaseInSeconds = 10)]
    public Task<SafeguardReply> OtherLease(SafeguardRequest request, CallContext context = default) => _reply;

    [Deduplicated("order-key", WindowInSeconds = 60, LeaseInSeconds = DeduplicatedAttribute.NoLease)]
    public Task<SafeguardReply> Same(SafeguardRequest request, CallContext context = default) => _reply;

    public Task<SafeguardReply> OnTheContract(SafeguardRequest request, CallContext context = default) => _reply;
}

[Deduplicated]
public class MappedSafeguardGrpcService : MappedSafeguardTest.MappedSafeguardTestBase
{
    [Deduplicated]
    public override Task<ProtoSafeguardReply> Attributed(ProtoSafeguardRequest request, ServerCallContext context)
        => Task.FromResult(new ProtoSafeguardReply());
}
