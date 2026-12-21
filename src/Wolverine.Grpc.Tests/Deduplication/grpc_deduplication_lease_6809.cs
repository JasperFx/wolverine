using System.Collections.Concurrent;
using System.ServiceModel;
using Grpc.Core;
using Grpc.Net.Client;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using ProtoBuf;
using ProtoBuf.Grpc;
using ProtoBuf.Grpc.Client;
using ProtoBuf.Grpc.Server;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.Sqlite;
using Xunit;

namespace Wolverine.Grpc.Tests.Deduplication;

/// <summary>
///     GH-6809. A <c>[Deduplicated]</c> gRPC method commits its claim before the call is forwarded and gives it back
///     only when the call throws, so a process killed mid-call left the key claimed for the whole deduplication window.
///     With a lease, the claim is held only for the lease while the call runs, extended to the window when it
///     succeeds, and taken over by the next call with the key once the lease has run out.
///
///     <para>
///     Against a real deduplication store (SQLite, which needs no container), with the application's clock a
///     <see cref="FakeTimeProvider" /> so that "the lease ran out" is a step in the test rather than a wait. A killed
///     call is a call whose handler never finishes: its claim is held, and nothing extends or releases it.
///     </para>
/// </summary>
public class grpc_deduplication_lease_6809 : IAsyncLifetime
{
    private readonly string _databaseDirectory =
        Path.Combine(Path.GetTempPath(), "wolverine-grpc-tests", $"lease_{Guid.NewGuid():N}");

    private readonly FakeTimeProvider _clock = new(DateTimeOffset.UtcNow);
    private WebApplication? _app;
    private GrpcChannel? _channel;
    private ILeasedEchoService _client = null!;

    public ValueTask InitializeAsync()
    {
        LeasedEchoHandler.Reset();
        return ValueTask.CompletedTask;
    }

    private async Task startAsync(Action<WolverineOptions>? configure = null)
    {
        Directory.CreateDirectory(_databaseDirectory);
        var connectionString = $"Data Source={Path.Combine(_databaseDirectory, "lease.db")}";

        var builder = WebApplication.CreateBuilder([]);
        builder.WebHost.UseTestServer();

        builder.Host.UseWolverine(opts =>
        {
            opts.ApplicationAssembly = typeof(grpc_deduplication_lease_6809).Assembly;
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.MessageDeduplicationMode = MessageDeduplicationMode.CompareByHash;
            opts.PersistMessagesWithSqlite(connectionString);
            opts.Services.AddResourceSetupOnStartup();

            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeType(typeof(LeasedEchoHandler));

            opts.Services.AddSingleton<TimeProvider>(_clock);

            configure?.Invoke(opts);
        });

        builder.Services.AddCodeFirstGrpc();
        builder.Services.AddWolverineGrpc();

        _app = builder.Build();
        _app.UseRouting();
        _app.MapWolverineGrpcServices();

        await _app.StartAsync();

        _channel = GrpcChannel.ForAddress("http://localhost",
            new GrpcChannelOptions { HttpHandler = _app.GetTestServer().CreateHandler() });
        _client = _channel.CreateGrpcService<ILeasedEchoService>();
    }

    public async ValueTask DisposeAsync()
    {
        // Lets any call still parked in the handler finish before the host goes away
        LeasedEchoHandler.Gate.TrySetResult();

        _channel?.Dispose();
        if (_app != null)
        {
            await _app.StopAsync();
            await _app.DisposeAsync();
        }

        try
        {
            Directory.Delete(_databaseDirectory, true);
        }
        catch (IOException)
        {
            // SQLite may still hold the file for a moment
        }
    }

    private static CallContext withKey(string key)
        => new(new CallOptions(new Metadata { { "idempotency-key", key } }));

    /// <summary>Start a call that parks in the handler, holding its claim, and wait until it is there.</summary>
    private async Task<Task<LeasedEchoReply>> startACallThatNeverFinishesAsync(
        Func<LeasedEchoRequest, CallContext, Task<LeasedEchoReply>> method, string key)
    {
        var abandoned = method(new LeasedEchoRequest { Name = LeasedEchoHandler.HangingName }, withKey(key));
        await LeasedEchoHandler.Parked.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        return abandoned;
    }

    [Fact]
    public async Task a_retry_while_the_lease_runs_is_refused()
    {
        await startAsync();

        await startACallThatNeverFinishesAsync(_client.Echo, "order-1");

        _clock.Advance(30.Seconds());

        var ex = await Should.ThrowAsync<RpcException>(async () =>
            await _client.Echo(new LeasedEchoRequest { Name = "retry" }, withKey("order-1")));
        ex.StatusCode.ShouldBe(StatusCode.AlreadyExists);

        LeasedEchoHandler.Received.ToArray().ShouldBe([LeasedEchoHandler.HangingName]);
    }

    [Fact]
    public async Task a_retry_after_the_lease_of_a_call_that_never_finished_runs()
    {
        await startAsync();

        await startACallThatNeverFinishesAsync(_client.Echo, "order-2");

        // The lease is 60 seconds
        _clock.Advance(61.Seconds());

        var reply = await _client.Echo(new LeasedEchoRequest { Name = "retry" }, withKey("order-2"));
        reply.Name.ShouldBe("retry");

        LeasedEchoHandler.Received.ToArray().ShouldBe([LeasedEchoHandler.HangingName, "retry"]);

        // And the retry holds the key now, so a third call is refused
        var ex = await Should.ThrowAsync<RpcException>(async () =>
            await _client.Echo(new LeasedEchoRequest { Name = "third" }, withKey("order-2")));
        ex.StatusCode.ShouldBe(StatusCode.AlreadyExists);
    }

    [Fact]
    public async Task a_call_that_succeeded_holds_the_key_for_the_whole_window()
    {
        await startAsync();

        await _client.Echo(new LeasedEchoRequest { Name = "first" }, withKey("order-3"));

        // Well past the lease, inside the hour's window
        _clock.Advance(30.Minutes());

        var ex = await Should.ThrowAsync<RpcException>(async () =>
            await _client.Echo(new LeasedEchoRequest { Name = "repeat" }, withKey("order-3")));
        ex.StatusCode.ShouldBe(StatusCode.AlreadyExists);

        // Past the window, the key is free again
        _clock.Advance(31.Minutes());
        (await _client.Echo(new LeasedEchoRequest { Name = "next day" }, withKey("order-3"))).Name
            .ShouldBe("next day");

        LeasedEchoHandler.Received.ToArray().ShouldBe(["first", "next day"]);
    }

    [Fact]
    public async Task a_call_that_failed_gives_the_key_back_at_once()
    {
        await startAsync();

        await Should.ThrowAsync<RpcException>(async () =>
            await _client.Echo(new LeasedEchoRequest { Name = LeasedEchoHandler.FailingName }, withKey("order-4")));

        (await _client.Echo(new LeasedEchoRequest { Name = "retry" }, withKey("order-4"))).Name.ShouldBe("retry");
    }

    [Fact]
    public async Task the_host_wide_lease_applies_to_a_method_that_sets_none()
    {
        await startAsync(opts => opts.Durability.DeduplicationLease = 2.Minutes());

        await startACallThatNeverFinishesAsync(_client.EchoWithHostLease, "order-5");

        _clock.Advance(1.Minutes());
        await Should.ThrowAsync<RpcException>(async () =>
            await _client.EchoWithHostLease(new LeasedEchoRequest { Name = "early" }, withKey("order-5")));

        _clock.Advance(90.Seconds());
        (await _client.EchoWithHostLease(new LeasedEchoRequest { Name = "retry" }, withKey("order-5"))).Name
            .ShouldBe("retry");
    }

    /// <summary>
    ///     The behaviour before leases, and still the default: without a lease, a call that never finishes holds the
    ///     key for the whole window.
    /// </summary>
    [Fact]
    public async Task without_a_lease_a_call_that_never_finished_holds_the_key_for_the_window()
    {
        await startAsync();

        await startACallThatNeverFinishesAsync(_client.EchoWithHostLease, "order-6");

        _clock.Advance(30.Minutes());

        var ex = await Should.ThrowAsync<RpcException>(async () =>
            await _client.EchoWithHostLease(new LeasedEchoRequest { Name = "retry" }, withKey("order-6")));
        ex.StatusCode.ShouldBe(StatusCode.AlreadyExists);
    }

    [Fact]
    public async Task a_method_can_turn_the_host_wide_lease_off()
    {
        await startAsync(opts => opts.Durability.DeduplicationLease = 1.Minutes());

        await startACallThatNeverFinishesAsync(_client.EchoWithoutLease, "order-7");

        _clock.Advance(30.Minutes());

        await Should.ThrowAsync<RpcException>(async () =>
            await _client.EchoWithoutLease(new LeasedEchoRequest { Name = "retry" }, withKey("order-7")));
    }
}

[ServiceContract]
[WolverineGrpcService]
public interface ILeasedEchoService
{
    [Deduplicated(LeaseInSeconds = 60, WindowInSeconds = 3600)]
    Task<LeasedEchoReply> Echo(LeasedEchoRequest request, CallContext context = default);

    // The host-wide DurabilitySettings.DeduplicationLease, which is off unless set
    [Deduplicated(WindowInSeconds = 3600)]
    Task<LeasedEchoReply> EchoWithHostLease(LeasedEchoRequest request, CallContext context = default);

    [Deduplicated(LeaseInSeconds = DeduplicatedAttribute.NoLease, WindowInSeconds = 3600)]
    Task<LeasedEchoReply> EchoWithoutLease(LeasedEchoRequest request, CallContext context = default);
}

[ProtoContract]
public class LeasedEchoRequest
{
    [ProtoMember(1)]
    public string? Name { get; set; }
}

[ProtoContract]
public class LeasedEchoReply
{
    [ProtoMember(1)]
    public string? Name { get; set; }
}

public static class LeasedEchoHandler
{
    public const string HangingName = "never finishes";
    public const string FailingName = "fail";

    public static ConcurrentQueue<string> Received { get; private set; } = new();

    /// <summary>A call named <see cref="HangingName" /> waits here, holding its claim, until the test ends.</summary>
    public static TaskCompletionSource Gate { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static TaskCompletionSource Parked { get; private set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Reset()
    {
        Received = new ConcurrentQueue<string>();
        Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Parked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static async Task<LeasedEchoReply> Handle(LeasedEchoRequest request)
    {
        Received.Enqueue(request.Name ?? "");

        if (request.Name == HangingName)
        {
            Parked.TrySetResult();
            await Gate.Task;
        }

        if (request.Name == FailingName) throw new InvalidOperationException("The echo failed");

        return new LeasedEchoReply { Name = request.Name };
    }
}
