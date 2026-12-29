using System.Collections.Concurrent;
using System.Diagnostics;
using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Extensions.ManagedClient;
using MQTTnet.Protocol;
using MQTTnet.Server;
using NSubstitute;
using Shouldly;
using Wolverine.Configuration;
using Wolverine.MQTT.Internals;
using Wolverine.Postgresql;
using Wolverine.Tracking;
using Wolverine.Transports;
using Wolverine.Util;

namespace Wolverine.MQTT.Tests;

/// <summary>
/// #6756. Against an in-process MQTTnet broker with a topic ACL that only allows the application's own topics, as
/// RabbitMQ's MQTT plugin does with topic permissions. RabbitMQ answers a refused SUBSCRIBE with SUBACK 0x87 and then
/// closes the connection, which the broker here can do too.
/// </summary>
public class mqtt_system_reply_topic_6756 : IAsyncLifetime
{
    private readonly int _port = PortFinder.GetAvailablePort();
    private readonly ConcurrentQueue<string> _subscriptions = new();
    private readonly ConcurrentQueue<MqttApplicationMessage> _published = new();
    private readonly RecordingLoggerProvider _logs = new();
    private MqttServer _server = null!;
    private int _connections;
    private IHost? _host;

    // Set by each test before the host starts
    private Func<string, bool> _refuse = _ => false;
    private bool _closeOnRefusal;

    public async ValueTask InitializeAsync()
    {
        _server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointPort(_port).Build());

        _server.ValidatingConnectionAsync += _ =>
        {
            Interlocked.Increment(ref _connections);
            return Task.CompletedTask;
        };

        _server.InterceptingSubscriptionAsync += e =>
        {
            _subscriptions.Enqueue(e.TopicFilter.Topic);

            if (_refuse(e.TopicFilter.Topic))
            {
                e.ProcessSubscription = false;
                e.Response.ReasonCode = MqttSubscribeReasonCode.NotAuthorized;

                if (_closeOnRefusal)
                {
                    // RabbitMQ's MQTT plugin sends the SUBACK and then closes the connection
                    _ = closeConnectionSoonAsync(e.ClientId);
                }
            }

            return Task.CompletedTask;
        };

        _server.InterceptingPublishAsync += e =>
        {
            _published.Enqueue(e.ApplicationMessage);
            return Task.CompletedTask;
        };

        await _server.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_host is not null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }

        await _server.StopAsync();
        _server.Dispose();
    }

    private async Task closeConnectionSoonAsync(string clientId)
    {
        await Task.Delay(100);

        var clients = await _server.GetClientsAsync();
        foreach (var client in clients.Where(x => x.Id == clientId))
        {
            await client.DisconnectAsync(new MqttServerClientDisconnectOptions
                { ReasonCode = MqttDisconnectReasonCode.NotAuthorized });
        }
    }

    private static bool isSystemReplyTopic(string topic) => topic.Contains("wolverine/response/");

    private async Task<IHost> startHostAsync(Action<MqttTransportExpression> configureMqtt,
        Action<WolverineOptions>? configure = null, TimeSpan? autoReconnectDelay = null, bool listenToAppTopic = true)
    {
        _host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.AddProvider(_logs))
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;

                var mqtt = opts.UseMqtt(builder => builder
                    .WithClientOptions(client => client.WithTcpServer("127.0.0.1", _port))
                    .WithAutoReconnectDelay(autoReconnectDelay ?? 5.Seconds()));
                configureMqtt(mqtt);

                if (listenToAppTopic)
                {
                    opts.ListenToMqttTopic("app/in");
                }

                configure?.Invoke(opts);
            }).StartAsync();

        return _host;
    }

    private MqttTransport transport() => _host!.GetRuntime().Options.Transports.GetOrCreate<MqttTransport>();

    private async Task waitForSubscriptionAsync(string topic)
    {
        var stopwatch = Stopwatch.StartNew();
        while (!_subscriptions.Contains(topic))
        {
            stopwatch.Elapsed.ShouldBeLessThan(10.Seconds(), $"The broker never saw a subscription to {topic}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task a_broker_that_refuses_the_reply_topic_and_closes_the_connection_is_not_reconnected_to_in_a_tight_loop()
    {
        _refuse = isSystemReplyTopic;
        _closeOnRefusal = true;

        // The reply topic is the last subscription restored on a reconnect, as in the issue, so the reconnect has
        // finished by the time the broker closes the connection
        await startHostAsync(_ => { }, autoReconnectDelay: 1.Seconds(), listenToAppTopic: false);

        // Before #6756 the client reconnected the moment the broker closed the connection, several times a second for
        // as long as it ran. Now it waits 1s, then 2s, then 4s
        (await SpecAssert.ContinuallyAsync(() => Volatile.Read(ref _connections) <= 4, 4.Seconds(),
                cancellation: TestContext.Current.CancellationToken))
            .ShouldBeTrue("no more than 4 connections are made in 4.Seconds()");

        _logs.Warnings.ShouldContain(x => x.Contains("refused the subscription") && x.Contains("wolverine/response/") &&
                                          x.Contains("NotAuthorized"));
        // The broker's DISCONNECT reason, which tells a refused subscription from, say, a duplicate ClientId
        _logs.Warnings.ShouldContain(x => x.Contains("before reconnecting") && x.Contains("(NotAuthorized)"));
    }

    [Fact]
    public async Task a_refused_subscription_is_logged_and_degrades_the_health_check()
    {
        _refuse = topic => topic == "app/in";

        await startHostAsync(_ => { });
        await waitForSubscriptionAsync("app/in");

        _logs.Warnings.ShouldContain(x => x.Contains("refused the subscription to topic app/in") &&
                                          x.Contains("NotAuthorized"));

        var result = await transport().BuildHealthCheck(_host!.GetRuntime()).CheckHealthAsync(TestContext.Current.CancellationToken);
        result.Status.ShouldBe(TransportHealthStatus.Degraded);
        result.Message!.ShouldContain("app/in (NotAuthorized)");
    }

    [Fact]
    public async Task granted_subscriptions_leave_the_health_check_healthy()
    {
        await startHostAsync(_ => { });
        await waitForSubscriptionAsync("app/in");

        var result = await transport().BuildHealthCheck(_host!.GetRuntime()).CheckHealthAsync(TestContext.Current.CancellationToken);
        result.Status.ShouldBe(TransportHealthStatus.Healthy);
    }

    [Fact]
    public async Task a_subscription_the_broker_grants_after_refusing_it_makes_the_health_check_healthy_again()
    {
        _refuse = topic => topic == "app/in";

        await startHostAsync(_ => { }, autoReconnectDelay: 200.Milliseconds());
        await waitForSubscriptionAsync("app/in");

        var healthCheck = transport().BuildHealthCheck(_host!.GetRuntime());
        (await healthCheck.CheckHealthAsync(TestContext.Current.CancellationToken)).Status
            .ShouldBe(TransportHealthStatus.Degraded);

        // The topic permission is granted, and the client resubscribes on its next connection
        _refuse = _ => false;
        foreach (var client in await _server.GetClientsAsync())
        {
            await client.DisconnectAsync(new MqttServerClientDisconnectOptions
                { ReasonCode = MqttDisconnectReasonCode.AdministrativeAction });
        }

        var stopwatch = Stopwatch.StartNew();
        TransportHealthResult result;
        while ((result = await healthCheck.CheckHealthAsync(TestContext.Current.CancellationToken)).Status !=
               TransportHealthStatus.Healthy)
        {
            stopwatch.Elapsed.ShouldBeLessThan(10.Seconds(), $"Still {result.Status}: {result.Message}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        _logs.Informations.ShouldContain(x => x.Contains("granted the subscription to topic app/in"));
    }

    private async Task<MqttApplicationMessage> waitForPublishedAsync(string topic)
    {
        var stopwatch = Stopwatch.StartNew();
        MqttApplicationMessage? sent;
        while ((sent = _published.FirstOrDefault(x => x.Topic == topic)) is null)
        {
            stopwatch.Elapsed.ShouldBeLessThan(10.Seconds(), $"Nothing was ever published to {topic}");
            await Task.Delay(50, TestContext.Current.CancellationToken);
        }

        return sent;
    }

    private static string? replyUriOf(MqttApplicationMessage message)
    {
        return message.UserProperties?.FirstOrDefault(x => x.Name == EnvelopeConstants.ReplyUriKey)?.Value;
    }

    [Fact]
    public async Task the_system_reply_topic_is_a_system_endpoint()
    {
        await startHostAsync(_ => { });

        var reply = transport().ReplyEndpoint().ShouldBeOfType<MqttTopic>();
        reply.Role.ShouldBe(EndpointRole.System);
        reply.EndpointName.ShouldBe(MqttTransport.ResponseEndpointName);
        reply.IsUsedForReplies.ShouldBeTrue();
        reply.TopicName.ShouldBe(transport().ResponseTopic);
    }

    [Fact]
    public async Task reply_topic_should_not_be_declared()
    {
        await startHostAsync(mqtt => mqtt.DisableSystemRequestReplyTopicDeclaration(),
            opts => opts.PublishMessage<ReplyTopicMessage6756>().ToMqttTopic("app/out"), listenToAppTopic: false);

        var mqttTransport = transport();
        mqttTransport.ReplyEndpoint().ShouldBeNull();
        mqttTransport.ResponseTopic.ShouldBeNull();
        mqttTransport.Topics.ShouldNotContain(x => isSystemReplyTopic(x.TopicName));

        await _host!.MessageBus().PublishAsync(new ReplyTopicMessage6756());
        var sent = await waitForPublishedAsync("app/out");

        sent.ResponseTopic.ShouldBeNull();
        replyUriOf(sent).ShouldBeNull();
        _subscriptions.ShouldNotContain(x => isSystemReplyTopic(x));
    }

    [Fact]
    public async Task without_the_reply_topic_replies_fall_back_to_a_listener_as_with_rabbit_mq()
    {
        await startHostAsync(mqtt => mqtt.DisableSystemRequestReplyTopicDeclaration(),
            opts => opts.PublishMessage<ReplyTopicMessage6756>().ToMqttTopic("app/out"));
        await waitForSubscriptionAsync("app/in");

        var mqttTransport = transport();
        mqttTransport.ReplyEndpoint().ShouldBeOfType<MqttTopic>().TopicName.ShouldBe("app/in");
        mqttTransport.ResponseTopic.ShouldBe("app/in");

        await _host!.MessageBus().PublishAsync(new ReplyTopicMessage6756());
        var sent = await waitForPublishedAsync("app/out");

        sent.ResponseTopic.ShouldBe("app/in");
        replyUriOf(sent).ShouldBe("mqtt://topic/app/in");
        _subscriptions.ShouldNotContain(x => isSystemReplyTopic(x));
    }

    [Fact]
    public async Task without_the_reply_topic_a_listener_marked_for_replies_wins()
    {
        await startHostAsync(mqtt => mqtt.DisableSystemRequestReplyTopicDeclaration(),
            opts => opts.ListenToMqttTopic("app/replies").UseForReplies());

        transport().ReplyEndpoint().ShouldBeOfType<MqttTopic>().TopicName.ShouldBe("app/replies");
        transport().ResponseTopic.ShouldBe("app/replies");
    }

    // GH-5053 for MQTT: the serverless modes listen for no replies, so they don't subscribe to a reply topic either
    [Theory]
    [InlineData(DurabilityMode.Serverless, false)]
    [InlineData(DurabilityMode.ServerlessWithOutbox, false)]
    [InlineData(DurabilityMode.Solo, true)]
    public async Task the_system_reply_topic_is_only_declared_outside_the_serverless_modes(DurabilityMode mode,
        bool expectReplyTopic)
    {
        await startHostAsync(_ => { }, opts =>
        {
            opts.Durability.Mode = mode;
            if (mode == DurabilityMode.ServerlessWithOutbox)
            {
                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "gh6756_mqtt");
                opts.Services.AddResourceSetupOnStartup();
            }

            opts.PublishMessage<ReplyTopicMessage6756>().ToMqttTopic("app/out");
        }, listenToAppTopic: false);

        await _host!.MessageBus().PublishAsync(new ReplyTopicMessage6756());
        var sent = await waitForPublishedAsync("app/out");

        var mqttTransport = transport();
        if (expectReplyTopic)
        {
            mqttTransport.ReplyEndpoint().ShouldNotBeNull();
            mqttTransport.Topics.Count(x => isSystemReplyTopic(x.TopicName)).ShouldBe(1);
            sent.ResponseTopic.ShouldBe(mqttTransport.ResponseTopic);
            replyUriOf(sent)!.ShouldContain(mqttTransport.ResponseTopic!);
        }
        else
        {
            mqttTransport.ReplyEndpoint().ShouldBeNull();
            mqttTransport.Topics.ShouldNotContain(x => isSystemReplyTopic(x.TopicName));
            sent.ResponseTopic.ShouldBeNull();
            replyUriOf(sent).ShouldBeNull();
        }
    }

    [Fact]
    public async Task the_reply_topic_prefix_is_prepended_to_the_system_reply_topic()
    {
        await startHostAsync(mqtt => mqtt.ReplyTopicPrefix("/app/acme/"));

        var expected = "app/acme/wolverine/response/" + _host!.GetRuntime().Options.UniqueNodeId.ToString("N");
        transport().ResponseTopic.ShouldBe(expected);
        transport().ReplyEndpoint().ShouldBeOfType<MqttTopic>().TopicName.ShouldBe(expected);

        await waitForSubscriptionAsync(expected);
    }

    [Fact]
    public async Task a_reply_comes_back_over_the_prefixed_reply_topic()
    {
        await startHostAsync(mqtt => mqtt.ReplyTopicPrefix("app/acme"));

        var replyTopic = transport().ResponseTopic!;
        replyTopic.ShouldStartWith("app/acme/wolverine/response/");
        await waitForSubscriptionAsync(replyTopic);
        await waitForSubscriptionAsync("app/in");

        // Through the MQTT endpoint, as a remote node would, rather than to the handler in this process
        var response = await _host!.MessageBus().EndpointFor(new Uri("mqtt://topic/app/in"))
            .InvokeAsync<ReplyTopicResponse6756>(new ReplyTopicRequest6756("acme"), TestContext.Current.CancellationToken,
                10.Seconds());

        response.Name.ShouldBe("acme");

        var request = await waitForPublishedAsync("app/in");
        request.ResponseTopic.ShouldBe(replyTopic);
        replyUriOf(request).ShouldBe("mqtt://topic/" + replyTopic);
        (await waitForPublishedAsync(replyTopic)).ShouldNotBeNull();
    }

    [Fact]
    public async Task a_topic_refused_on_every_reconnect_is_warned_about_once()
    {
        _refuse = topic => topic == "app/in";

        await startHostAsync(_ => { }, autoReconnectDelay: 100.Milliseconds());
        await waitForSubscriptionAsync("app/in");

        for (var i = 0; i < 2; i++)
        {
            var subscribed = _subscriptions.Count(x => x == "app/in");
            foreach (var client in await _server.GetClientsAsync())
            {
                await client.DisconnectAsync(new MqttServerClientDisconnectOptions
                    { ReasonCode = MqttDisconnectReasonCode.AdministrativeAction });
            }

            var stopwatch = Stopwatch.StartNew();
            while (_subscriptions.Count(x => x == "app/in") == subscribed)
            {
                stopwatch.Elapsed.ShouldBeLessThan(10.Seconds(), "The client never resubscribed to app/in");
                await Task.Delay(50, TestContext.Current.CancellationToken);
            }
        }

        _subscriptions.Count(x => x == "app/in").ShouldBeGreaterThanOrEqualTo(3);
        _logs.Warnings.Count(x => x.Contains("refused the subscription to topic app/in")).ShouldBe(1);
    }

    private class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Warnings { get; } = new();
        public ConcurrentQueue<string> Informations { get; } = new();

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(this);

        public void Dispose()
        {
        }

        private class RecordingLogger(RecordingLoggerProvider parent) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
                Func<TState, Exception?, string> formatter)
            {
                if (logLevel == LogLevel.Warning)
                {
                    parent.Warnings.Enqueue(formatter(state, exception));
                }
                else if (logLevel == LogLevel.Information)
                {
                    parent.Informations.Enqueue(formatter(state, exception));
                }
            }
        }
    }
}

public class mqtt_reply_topic_prefix_validation_6756
{
    [Theory]
    [InlineData("")]
    [InlineData("/")]
    [InlineData("app/+/x")]
    [InlineData("app/#")]
    public void an_invalid_prefix_is_rejected(string prefix)
    {
        var options = new WolverineOptions();
        var mqtt = options.UseMqttWithLocalBroker();

        Should.Throw<ArgumentOutOfRangeException>(() => mqtt.ReplyTopicPrefix(prefix));
    }
}

public class mqtt_reply_endpoint_fallback_6756
{
    private readonly MqttTransport theTransport = new();

    private void listenTo(string topicName, bool forReplies = false)
    {
        var topic = theTransport.Topics[topicName];
        topic.IsListener = true;
        topic.IsUsedForReplies = forReplies;
    }

    [Fact]
    public void a_wildcard_or_shared_listener_cannot_take_replies()
    {
        listenTo("app/#", forReplies: true);
        listenTo("app/+/in");
        listenTo("$share/group/app/in");

        theTransport.ReplyEndpoint().ShouldBeNull();
    }

    [Fact]
    public void the_first_concrete_listener_takes_replies()
    {
        listenTo("app/#");
        listenTo("$share/group/app/in");
        listenTo("app/in");

        theTransport.ReplyEndpoint().ShouldBeOfType<MqttTopic>().TopicName.ShouldBe("app/in");
    }

    [Fact]
    public void a_concrete_listener_marked_for_replies_wins()
    {
        listenTo("app/in");
        listenTo("app/#", forReplies: true);
        listenTo("app/replies", forReplies: true);

        theTransport.ReplyEndpoint().ShouldBeOfType<MqttTopic>().TopicName.ShouldBe("app/replies");
    }
}

public class mqtt_tenant_refused_subscription_health_6756
{
    private static async Task<ManagedMqttClient> connectedClientAsync(MqttClientSubscribeResultCode resultCode)
    {
        var inner = Substitute.For<IMqttClient>();
        inner.IsConnected.Returns(true);
        inner.SubscribeAsync(Arg.Any<MqttClientSubscribeOptions>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var filter = call.Arg<MqttClientSubscribeOptions>().TopicFilters[0];
            return Task.FromResult(new MqttClientSubscribeResult(1, [new MqttClientSubscribeResultItem(filter, resultCode)],
                null, []));
        });

        var managed = new ManagedMqttClient(inner);
        await managed.SubscribeAsync("app/in");
        return managed;
    }

    [Fact]
    public async Task a_subscription_a_tenant_broker_refused_degrades_the_health_check()
    {
        var transport = new MqttTransport
        {
            Client = await connectedClientAsync(MqttClientSubscribeResultCode.GrantedQoS1)
        };
        transport.Tenants["tenant-a"].Client = await connectedClientAsync(MqttClientSubscribeResultCode.NotAuthorized);

        var result = await new MqttHealthCheck(transport).CheckHealthAsync(TestContext.Current.CancellationToken);

        result.Status.ShouldBe(TransportHealthStatus.Degraded);
        result.Message.ShouldBe("The MQTT broker refused the subscription to app/in (NotAuthorized) for tenant tenant-a");
    }
}

public record ReplyTopicMessage6756;

public record ReplyTopicRequest6756(string Name);

public record ReplyTopicResponse6756(string Name);

public static class ReplyTopicRequest6756Handler
{
    public static ReplyTopicResponse6756 Handle(ReplyTopicRequest6756 request) => new(request.Name);
}
