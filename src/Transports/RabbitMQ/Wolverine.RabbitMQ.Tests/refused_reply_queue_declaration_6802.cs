using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Bobcat;
using JasperFx.Core;
using NSubstitute;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.RabbitMQ.Internal;
using Wolverine.Runtime;
using Wolverine.Transports;
using Wolverine.Tracking;
using Xunit;

namespace Wolverine.RabbitMQ.Tests;

/// <summary>
/// GH-6802. A virtual host user whose configure permission only allows the application's own names, as a
/// least-privilege broker set-up does. Wolverine's system reply queue, wolverine.response.{guid}, does not match it,
/// so the broker refuses its queue.declare with 403 ACCESS_REFUSED, which closes the channel (not the connection)
/// </summary>
public class refused_reply_queue_declaration_6802 : IAsyncLifetime
{
    private readonly string theVirtualHost = "t73-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string theUser = "t73-" + Guid.NewGuid().ToString("N")[..8];
    private const string thePassword = "t73-password";
    public async ValueTask InitializeAsync()
    {
        await RabbitMqManagement.PutAsync($"vhosts/{theVirtualHost}", new { });
        await RabbitMqManagement.PutAsync($"permissions/{theVirtualHost}/guest",
            new { configure = ".*", write = ".*", read = ".*" });
        await RabbitMqManagement.PutAsync($"users/{theUser}", new { password = thePassword, tags = "" });

        // Only the application's own names may be declared
        await RabbitMqManagement.PutAsync($"permissions/{theVirtualHost}/{theUser}",
            new { configure = "^myapp\\..*", write = ".*", read = ".*" });

        // The application's own queue exists already, created out of band
        await RabbitMqManagement.PutAsync($"queues/{theVirtualHost}/myapp.orders",
            new { durable = true, auto_delete = false });
    }

    public async ValueTask DisposeAsync()
    {
        await RabbitMqManagement.DeleteAsync($"vhosts/{theVirtualHost}");
        await RabbitMqManagement.DeleteAsync($"users/{theUser}");
    }

    private IHostBuilder hostAs(RecordingLogs logs, Action<RabbitMqTransportExpression>? configure = null)
    {
        return Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(logs))
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RabbitPing6802Handler));
                var rabbit = opts.UseRabbitMq(f =>
                {
                    f.HostName = "localhost";
                    f.Port = RabbitTesting.LanePort;
                    f.VirtualHost = theVirtualHost;
                    f.UserName = theUser;
                    f.Password = thePassword;
                });

                configure?.Invoke(rabbit);

                opts.ListenToRabbitQueue("myapp.orders");
            });
    }

    [Fact]
    public async Task a_refused_reply_queue_is_rebuilt_on_a_back_off_not_in_a_tight_loop()
    {
        var logs = new RecordingLogs();
        using var host = hostAs(logs).Build();

        // Start-up fails, loudly, as it always has
        var ex = await Should.ThrowAsync<Exception>(() => host.StartAsync(TestContext.Current.CancellationToken));
        ex.Message.ShouldContain("ACCESS_REFUSED");

        // Before GH-6802: ~2,700 channel shutdowns and ~8,000 log lines in these five seconds, forever after
        await Task.Delay(5.Seconds(), TestContext.Current.CancellationToken);
        var shutdowns = logs.Count("Unexpected channel shutdown");
        TestContext.Current.TestOutputHelper!.WriteLine($"channel shutdowns in 5s: {shutdowns}; log lines: {logs.Count()}");
        shutdowns.ShouldBeLessThan(10);
        logs.Count("ACCESS_REFUSED").ShouldBeGreaterThan(0);

        // Nothing keeps rebuilding once the host is gone
        await host.StopAsync(TestContext.Current.CancellationToken);
        host.Dispose();
        var afterDisposal = logs.Count("Unexpected channel shutdown");
        (await SpecAssert.ContinuallyAsync("logs.Count(\"Unexpected channel shutdown\")",
                () => logs.Count("Unexpected channel shutdown"), afterDisposal, 3.Seconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("no channel shutdown is logged for 3.Seconds() once the host is gone");
    }

    [Fact]
    public async Task a_reply_queue_refused_after_a_reconnect_takes_down_only_its_own_listener()
    {
        var logs = new RecordingLogs();

        // Allowed to declare anything at first
        await RabbitMqManagement.PutAsync($"permissions/{theVirtualHost}/{theUser}",
            new { configure = ".*", write = ".*", read = ".*" });

        using var host = await hostAs(logs).StartAsync(TestContext.Current.CancellationToken);
        var runtime = host.GetRuntime();
        var reply = runtime.Options.RabbitMqTransport().Queues.Single(x => x.QueueName.StartsWith("wolverine.response."));

        // Then the permission is narrowed, and the connection drops. RabbitMQ caches permissions per channel, so
        // only the new channels of the recovered connection see the refusal
        await RabbitMqManagement.PutAsync($"permissions/{theVirtualHost}/{theUser}",
            new { configure = "^myapp\\..*", write = ".*", read = ".*" });
        await RabbitMqManagement.CloseConnectionsOfAsync(theUser);

        // Before GH-6802 the client's own topology recovery re-declared the reply queue, was refused, and the
        // listening connection never came back: every listener on it, myapp.orders included, stayed dead, with no
        // log line saying why
        var orders = runtime.Options.RabbitMqTransport().Queues["myapp.orders"];
        await waitUntilAsync(() => stateOf(runtime, orders.Uri) == TransportConnectionState.Connected, 30.Seconds());

        // The reply listener alone keeps failing, on a back-off, and says so to the health checks
        var shutdownsBefore = logs.Count("Unexpected channel shutdown");
        (await SpecAssert.ContinuallyAsync(() => logs.Count("Unexpected channel shutdown") - shutdownsBefore < 10, 5.Seconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("fewer than 10 channel shutdowns are logged in 5.Seconds()");

        stateOf(runtime, reply.Uri).ShouldBe(TransportConnectionState.Disconnected);
        stateOf(runtime, orders.Uri).ShouldBe(TransportConnectionState.Connected);
        logs.Count("403 ACCESS_REFUSED").ShouldBeGreaterThan(0);
    }

    private static TransportConnectionState stateOf(IWolverineRuntime runtime, Uri uri)
    {
        return runtime.Endpoints.CollectEndpointHealth()
            .Single(x => x.Direction == EndpointDirection.Listening && x.Uri == uri).ConnectionState;
    }

    private static async Task waitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("The condition was never met");
            await Task.Delay(250.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task a_system_queue_prefix_lets_the_restricted_user_declare_the_reply_queue()
    {
        var logs = new RecordingLogs();

        using var host = await hostAs(logs, rabbit =>
        {
            #region sample_rabbitmq_system_queue_prefix
            // The user's configure permission is "^myapp\..*", so Wolverine's own reply queue
            // goes under the same prefix: myapp.wolverine.response.{guid}
            rabbit.SystemQueuePrefix("myapp");
            #endregion
        }).StartAsync(TestContext.Current.CancellationToken);

        var reply = (RabbitMqQueue)host.GetRuntime().Options.RabbitMqTransport().ReplyEndpoint()!;
        reply.QueueName.ShouldStartWith("myapp.wolverine.response.");

        logs.Count("ACCESS_REFUSED").ShouldBe(0);

        var (_, pong) = await host.TrackActivity()
            .IncludeExternalTransports()
            .Timeout(30.Seconds())
            .InvokeAndWaitAsync<RabbitPong6802>(new RabbitPing6802("Josh Allen"),
                new Uri("rabbitmq://queue/myapp.orders"));

        pong!.Name.ShouldBe("Josh Allen");
    }
}

public record RabbitPing6802(string Name);

public record RabbitPong6802(string Name);

public static class RabbitPing6802Handler
{
    public static RabbitPong6802 Handle(RabbitPing6802 ping) => new(ping.Name);
}

internal static class RabbitMqManagement
{
    private static HttpClient client()
    {
        var handler = new HttpClientHandler { Credentials = new NetworkCredential("guest", "guest") };
        return new HttpClient(handler) { BaseAddress = new Uri("http://localhost:" + RabbitTesting.LaneManagementPort + "/api/") };
    }

    public static async Task PutAsync(string path, object body)
    {
        using var http = client();
        var response = await http.PutAsJsonAsync(path, body);
        response.IsSuccessStatusCode.ShouldBeTrue($"PUT {path}: {response.StatusCode} {await response.Content.ReadAsStringAsync()}");
    }

    public static async Task CloseConnectionsOfAsync(string user)
    {
        using var http = client();

        // The management API lists a new connection only once its statistics are in, a few seconds later
        var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var connections = (await http.GetFromJsonAsync<List<ConnectionInfo>>("connections"))!
                .Where(x => x.user == user).ToArray();
            if (connections.Length > 0)
            {
                foreach (var connection in connections)
                {
                    await http.DeleteAsync("connections/" + Uri.EscapeDataString(connection.name));
                }

                return;
            }

            await Task.Delay(250);
        }

        throw new TimeoutException($"No connection of user {user} showed up in the management API");
    }

    // ReSharper disable InconsistentNaming
    private record ConnectionInfo(string name, string user);
    // ReSharper restore InconsistentNaming

    public static async Task DeleteAsync(string path)
    {
        using var http = client();
        await http.DeleteAsync(path);
    }
}

internal sealed class RecordingLogs : ILoggerProvider
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public int Count(string? containing = null) =>
        containing == null ? Lines.Count : Lines.Count(x => x.Contains(containing));

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(RecordingLogs parent, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (logLevel < LogLevel.Information) return;
            parent.Lines.Enqueue($"{DateTime.UtcNow:HH:mm:ss.fff} {logLevel} {category}: {formatter(state, exception)} {exception?.Message}");
        }
    }
}

/// <summary>
/// GH-6802, without a broker
/// </summary>
public class rabbit_mq_system_queue_rules_6802
{
    [Fact]
    public void the_first_rebuild_is_immediate_and_the_rest_back_off_to_thirty_seconds()
    {
        RabbitMqListener.ChannelRebuildDelay(1).ShouldBe(TimeSpan.Zero);
        RabbitMqListener.ChannelRebuildDelay(2).ShouldBe(1.Seconds());
        RabbitMqListener.ChannelRebuildDelay(3).ShouldBe(2.Seconds());
        RabbitMqListener.ChannelRebuildDelay(7).ShouldBe(30.Seconds());
        RabbitMqListener.ChannelRebuildDelay(1000).ShouldBe(30.Seconds());
    }

    [Fact]
    public void system_queue_names_are_unchanged_by_default()
    {
        var options = new WolverineOptions();
        options.UseRabbitMq().EnableWolverineControlQueues();

        var transport = options.RabbitMqTransport();
        transport.PrefixSystemQueueName("wolverine.response.x").ShouldBe("wolverine.response.x");
        ((RabbitMqQueue)options.Transports.NodeControlEndpoint!).QueueName.ShouldStartWith("wolverine.control.");
    }

    [Fact]
    public void the_prefix_applies_to_the_control_queue_whichever_comes_first()
    {
        var before = new WolverineOptions();
        before.UseRabbitMq().SystemQueuePrefix("myapp").EnableWolverineControlQueues();
        ((RabbitMqQueue)before.Transports.NodeControlEndpoint!).QueueName.ShouldStartWith("myapp.wolverine.control.");

        var after = new WolverineOptions();
        after.UseRabbitMq().EnableWolverineControlQueues();
        after.ConfigureRabbitMq().SystemQueuePrefix("myapp.");

        var control = (RabbitMqQueue)after.Transports.NodeControlEndpoint!;
        control.QueueName.ShouldStartWith("myapp.wolverine.control.");
        after.RabbitMqTransport().Queues.ShouldNotContain(x => x.QueueName.StartsWith("wolverine.control."));
    }

    [Fact]
    public void the_clients_topology_recovery_leaves_the_system_queues_to_wolverine()
    {
        var options = new WolverineOptions();
        options.UseRabbitMq(f =>
        {
            // A filter of the application's own is kept for every other queue
            f.TopologyRecoveryFilter = new global::RabbitMQ.Client.TopologyRecoveryFilter
            {
                QueueFilter = q => q.Name != "excluded-by-the-application"
            };
        }).EnableWolverineControlQueues();

        var transport = options.RabbitMqTransport();
        var control = ((RabbitMqQueue)options.Transports.NodeControlEndpoint!).QueueName;
        transport.Queues["orders"].QueueName.ShouldBe("orders");

        var filter = transport.ConnectionFactory!.TopologyRecoveryFilter.QueueFilter!;
        filter(recordedQueue(control)).ShouldBeFalse();
        filter(recordedQueue("orders")).ShouldBeTrue();
        filter(recordedQueue("excluded-by-the-application")).ShouldBeFalse();

        var consumers = transport.ConnectionFactory!.TopologyRecoveryFilter.ConsumerFilter!;
        consumers(recordedConsumer(control)).ShouldBeFalse();
        consumers(recordedConsumer("orders")).ShouldBeTrue();
    }

    private static global::RabbitMQ.Client.IRecordedQueue recordedQueue(string name)
    {
        var queue = NSubstitute.Substitute.For<global::RabbitMQ.Client.IRecordedQueue>();
        queue.Name.Returns(name);
        return queue;
    }

    private static global::RabbitMQ.Client.IRecordedConsumer recordedConsumer(string queueName)
    {
        var consumer = NSubstitute.Substitute.For<global::RabbitMQ.Client.IRecordedConsumer>();
        consumer.Queue.Returns(queueName);
        return consumer;
    }
}
