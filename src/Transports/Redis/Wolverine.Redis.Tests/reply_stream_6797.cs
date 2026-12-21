using Wolverine.Transports;
using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using Shouldly;
using StackExchange.Redis;
using Wolverine.Configuration;
using Wolverine.Redis.Internal;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.Redis.Tests;

public record RedisReplyPing(string Name);

public record RedisReplyPong(string Name);

public static class RedisReplyPingHandler
{
    public static RedisReplyPong Handle(RedisReplyPing ping) => new(ping.Name);
}

internal static class ReplyStreams6797
{
    public static async Task<IConnectionMultiplexer> AdminAsync() =>
        await ConnectionMultiplexer.ConnectAsync(RedisContainerFixture.ConnectionString);

    // The application stream exists already, as it would when an operator provisions it
    public static async Task<string> CreateApplicationStreamAsync(string prefix)
    {
        var stream = prefix + Guid.NewGuid().ToString("N")[..8];
        await using var admin = await AdminAsync();
        await admin.GetDatabase().StreamCreateConsumerGroupAsync(stream, "app", "$", true);
        return stream;
    }

    public static string ReplyStreamKeyOf(IHost host) =>
        host.GetRuntime().Options.Transports.GetOrCreate<RedisTransport>().ReplyStream!.StreamKey;
}

/// <summary>
/// GH-6797. The per-node reply stream is Wolverine's own, but with AutoProvision off nothing created it, and the
/// listener refused to start because its stream and consumer group did not exist. Every reply stream was also left
/// behind for good when its node went away
/// </summary>
public class reply_stream_without_auto_provision_6797
{
    [Fact]
    public async Task the_host_starts_and_request_reply_works_without_auto_provision()
    {
        var stream = await ReplyStreams6797.CreateApplicationStreamAsync("rr6797-");

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "rr6797";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RedisReplyPingHandler));

                // No AutoProvision()
                opts.UseRedisTransport(RedisContainerFixture.ConnectionString);

                opts.ListenToRedisStream(stream, "app");
                opts.PublishMessage<RedisReplyPing>().ToRedisStream(stream);
            }).StartAsync(TestContext.Current.CancellationToken);

        var (_, pong) = await host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .InvokeAndWaitAsync<RedisReplyPong>(new RedisReplyPing("Josh Allen"));

        pong!.Name.ShouldBe("Josh Allen");
    }

    [Fact]
    public async Task the_reply_stream_carries_an_expiry_and_is_deleted_when_the_host_stops()
    {
        string replyKey;

        await using var admin = await ReplyStreams6797.AdminAsync();
        var db = admin.GetDatabase();

        using (var host = await Host.CreateDefaultBuilder()
                   .UseWolverine(opts =>
                   {
                       opts.ServiceName = "rr6797-expiry";
                       opts.Discovery.DisableConventionalDiscovery();
                       opts.UseRedisTransport(RedisContainerFixture.ConnectionString).AutoProvision();
                   }).StartAsync(TestContext.Current.CancellationToken))
        {
            replyKey = ReplyStreams6797.ReplyStreamKeyOf(host);

            (await db.KeyExistsAsync(replyKey)).ShouldBeTrue();

            var ttl = await db.KeyTimeToLiveAsync(replyKey);
            ttl.ShouldNotBeNull("the reply stream has no expiry, so a crashed node would leave it behind forever");
            ttl.Value.ShouldBeGreaterThan(25.Minutes());
            ttl.Value.ShouldBeLessThanOrEqualTo(30.Minutes());

            await host.StopAsync(TestContext.Current.CancellationToken);
        }

        (await db.KeyExistsAsync(replyKey)).ShouldBeFalse("a graceful shutdown left the node's reply stream behind");
    }

    [Fact]
    public async Task the_reply_stream_heals_when_it_disappears_under_a_running_node()
    {
        var stream = await ReplyStreams6797.CreateApplicationStreamAsync("rr6797-heal-");

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "rr6797-heal";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RedisReplyPingHandler));
                opts.UseRedisTransport(RedisContainerFixture.ConnectionString);
                opts.ListenToRedisStream(stream, "app");
                opts.PublishMessage<RedisReplyPing>().ToRedisStream(stream);
            }).StartAsync(TestContext.Current.CancellationToken);

        // What an expiry that was never refreshed, or another process's clean up, would do
        await using (var admin = await ReplyStreams6797.AdminAsync())
        {
            await admin.GetDatabase().KeyDeleteAsync(ReplyStreams6797.ReplyStreamKeyOf(host));
        }

        await Task.Delay(1.Seconds(), TestContext.Current.CancellationToken);

        var (_, pong) = await host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .InvokeAndWaitAsync<RedisReplyPong>(new RedisReplyPing("Von Miller"));

        pong!.Name.ShouldBe("Von Miller");
    }
}

/// <summary>
/// GH-6797. Redis ACLs are key-pattern based (<c>~myapp:*</c>), and the reply stream's key could not be prefixed
/// </summary>
public class reply_stream_prefix_6797
{
    [Fact]
    public void the_prefix_goes_in_front_of_the_reply_stream_key()
    {
        var transport = new RedisTransport();
        transport.BuildReplyStreamKey("wolverine.response.app.1").ShouldBe("wolverine.response.app.1");

        transport.ReplyStreamPrefix = "myapp";
        transport.BuildReplyStreamKey("wolverine.response.app.1").ShouldBe("myapp:wolverine.response.app.1");

        transport.ReplyStreamPrefix = "myapp:";
        transport.BuildReplyStreamKey("wolverine.response.app.1").ShouldBe("myapp:wolverine.response.app.1");
    }

    [Theory]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(":")]
    [InlineData("a/b")]
    public void an_unusable_prefix_is_refused(string prefix)
    {
        var options = new WolverineOptions();
        Should.Throw<ArgumentOutOfRangeException>(() =>
            options.UseRedisTransport(RedisContainerFixture.ConnectionString).ReplyStreamPrefix(prefix));
    }

    private static async Task<string> createRestrictedUserAsync(string stream)
    {
        var user = "rr6797-" + Guid.NewGuid().ToString("N")[..8];

        await using var admin = await ReplyStreams6797.AdminAsync();

        // May touch the application stream (and its :scheduled key) and anything under myapp:, nothing else
        await admin.GetDatabase().ExecuteAsync("ACL", "SETUSER", user, "on", ">secret", "resetkeys",
            "~myapp:*", $"~{stream}*", "+@all");

        return $"{RedisContainerFixture.ConnectionString},user={user},password=secret";
    }

    [Fact]
    public async Task an_acl_user_is_refused_the_default_reply_stream_but_keeps_its_connection()
    {
        var stream = await ReplyStreams6797.CreateApplicationStreamAsync("rr6797-acl-");
        var connectionString = await createRestrictedUserAsync(stream);
        var logs = new RecordingLogs();

        using var host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(logs))
            .UseWolverine(opts =>
            {
                opts.ServiceName = "rr6797-acl";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RedisReplyPingHandler));
                opts.UseRedisTransport(connectionString);
                opts.ListenToRedisStream(stream, "app");
                opts.PublishMessage<RedisReplyPing>().ToRedisStream(stream);
            }).StartAsync(TestContext.Current.CancellationToken);

        // Give the reply stream's receive loop a few polls against the refusal
        await Task.Delay(3.Seconds(), TestContext.Current.CancellationToken);

        logs.Messages.ShouldContain(x => x.Contains("NOPERM"));

        // StackExchange.Redis treats NOPERM as a command error: the multiplexer stays connected, and the
        // application listener on the same connection keeps working
        var transport = host.GetRuntime().Options.Transports.GetOrCreate<RedisTransport>();
        transport.GetConnection().IsConnected.ShouldBeTrue();

        // GH-6803: the reply stream's receive loop knows it is refused, rather than reading Running while it logs
        // an error a second, so the health checks can say so
        var reply = host.GetRuntime().Endpoints.CollectEndpointHealth()
            .Single(x => x.Direction == EndpointDirection.Listening && x.Uri.ToString().Contains("wolverine.response"));
        reply.ReceiveLoopStatus.ShouldBe(ReceiveLoopStatus.NotAuthorized);
        logs.Messages.Count(x => x.Contains("is not authorized")).ShouldBe(1);

        var session = await host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new RedisReplyPing("Stefon Diggs"));

        session.Received.SingleMessage<RedisReplyPing>().Name.ShouldBe("Stefon Diggs");
    }

    [Fact]
    public async Task an_acl_user_gets_replies_through_a_prefixed_reply_stream()
    {
        var stream = await ReplyStreams6797.CreateApplicationStreamAsync("rr6797-acl-");
        var connectionString = await createRestrictedUserAsync(stream);

        #region sample_redis_reply_stream_prefix

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "rr6797-acl";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RedisReplyPingHandler));

                opts.UseRedisTransport(connectionString)
                    // The reply stream becomes myapp:wolverine.response.{service}.{node},
                    // which a Redis ACL key pattern of ~myapp:* allows
                    .ReplyStreamPrefix("myapp");

                opts.ListenToRedisStream(stream, "app");
                opts.PublishMessage<RedisReplyPing>().ToRedisStream(stream);
            }).StartAsync(TestContext.Current.CancellationToken);

        #endregion

        ReplyStreams6797.ReplyStreamKeyOf(host).ShouldStartWith("myapp:wolverine.response.rr6797-acl.");

        var (_, pong) = await host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .InvokeAndWaitAsync<RedisReplyPong>(new RedisReplyPing("Josh Allen"));

        pong!.Name.ShouldBe("Josh Allen");
    }
}

/// <summary>
/// GH-6795. The serverless modes listen for nothing, so each cold start built a reply stream and consumer group
/// nobody consumed, which Redis kept forever, and stamped a reply-uri that pointed at it
/// </summary>
public class serverless_reply_stream_6795
{
    private static IWolverineRuntime runtimeFor(WolverineOptions options)
    {
        var runtime = Substitute.For<IWolverineRuntime>();
        runtime.Options.Returns(options);
        runtime.DurabilitySettings.Returns(options.Durability);
        runtime.Logger.Returns(NullLogger.Instance);
        return runtime;
    }

    [Theory]
    [InlineData(DurabilityMode.Serverless, false)]
    [InlineData(DurabilityMode.ServerlessWithOutbox, false)]
    [InlineData(DurabilityMode.Solo, true)]
    [InlineData(DurabilityMode.Balanced, true)]
    public async Task the_reply_stream_is_only_built_outside_the_serverless_modes(DurabilityMode mode, bool expected)
    {
        var options = new WolverineOptions { ServiceName = "serverless6795" };
        options.Durability.Mode = mode;
        options.UseRedisTransport(RedisContainerFixture.ConnectionString);

        var transport = options.Transports.GetOrCreate<RedisTransport>();
        await transport.InitializeEndpointsAsync(runtimeFor(options));

        transport.Endpoints().Any(x => x.Role == EndpointRole.System && x.IsUsedForReplies).ShouldBe(expected);

        // With no listener of its own there is nothing to stamp as the reply-uri either
        (transport.ReplyEndpoint() != null).ShouldBe(expected);
    }
}

internal class RecordingLogs : ILoggerProvider
{
    private readonly ConcurrentQueue<string> _messages = new();

    public IReadOnlyList<string> Messages => _messages.ToArray();

    public ILogger CreateLogger(string categoryName) => new Recorder(this);

    public void Dispose()
    {
    }

    private class Recorder(RecordingLogs parent) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            parent._messages.Enqueue(formatter(state, exception) + " " + exception);
        }
    }
}
