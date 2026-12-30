using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet.Diagnostics.Logger;
using MQTTnet.Protocol;
using Wolverine.MQTT.Internals;

namespace MQTTnet.Extensions.ManagedClient;

public class ManagedMqttClientOptions
{
    public MqttClientOptions ClientOptions { get; set; } = new();
    public int MaxPendingMessages { get; set; } = 10000;
    public TimeSpan AutoReconnectDelay { get; set; } = TimeSpan.FromSeconds(5);
}

public class ManagedMqttClientOptionsBuilder
{
    private MqttClientOptions _clientOptions = new();
    private int _maxPendingMessages = 10000;
    private TimeSpan _autoReconnectDelay = TimeSpan.FromSeconds(5);

    public ManagedMqttClientOptionsBuilder WithMaxPendingMessages(int maxPendingMessages)
    {
        if (maxPendingMessages <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(maxPendingMessages), "Max pending messages must be greater than zero");
        }

        _maxPendingMessages = maxPendingMessages;
        return this;
    }

    public ManagedMqttClientOptionsBuilder WithAutoReconnectDelay(TimeSpan autoReconnectDelay)
    {
        if (autoReconnectDelay <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(autoReconnectDelay), "Auto reconnect delay must be greater than zero");
        }

        _autoReconnectDelay = autoReconnectDelay;
        return this;
    }

    public ManagedMqttClientOptionsBuilder WithClientOptions(Action<MqttClientOptionsBuilder> configure)
    {
        var builder = new MqttClientOptionsBuilder();
        configure(builder);
        _clientOptions = builder.Build();

        return this;
    }

    public ManagedMqttClientOptions Build()
    {
        return new ManagedMqttClientOptions
        {
            ClientOptions = _clientOptions,
            MaxPendingMessages = _maxPendingMessages,
            AutoReconnectDelay = _autoReconnectDelay
        };
    }
}

public class ManagedMqttApplicationMessage
{
    public MqttApplicationMessage ApplicationMessage { get; set; } = null!;
    public Guid Id { get; set; }
}

public interface IManagedMqttClient : IDisposable
{
    event Func<MqttApplicationMessageReceivedEventArgs, Task> ApplicationMessageReceivedAsync;
    event Func<MqttClientConnectedEventArgs, Task> ConnectedAsync;
    event Func<MqttClientDisconnectedEventArgs, Task> DisconnectedAsync;

    bool IsConnected { get; }
    IMqttClient InternalClient { get; }

    /// <summary>
    /// Messages enqueued but not yet published to the broker, as on MQTTnet 4's managed client
    /// </summary>
    int PendingApplicationMessagesCount { get; }

    Task StartAsync(ManagedMqttClientOptions options);
    Task StopAsync();
    Task PingAsync(CancellationToken cancellationToken = default);
    Task EnqueueAsync(ManagedMqttApplicationMessage message);
    Task EnqueueAsync(string topic, string payload, MqttQualityOfServiceLevel qualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce, bool retain = false);
    Task SubscribeAsync(string topic, MqttQualityOfServiceLevel qualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce);
}

internal class ManagedMqttClient : IManagedMqttClient
{
    private readonly IMqttClient _client;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private readonly object _pendingLock = new();
    private readonly Queue<MqttApplicationMessage> _pendingMessages = new();
    private readonly SemaphoreSlim _publishingLock = new(1, 1);
    private readonly object _reconnectLock = new();
    private readonly Dictionary<string, MqttQualityOfServiceLevel> _subscriptions = new();
    private readonly ConcurrentDictionary<string, MqttClientSubscribeResultCode> _refusedSubscriptions = new();
    private readonly MqttReconnectBackoff _backoff = new();
    private CancellationTokenSource? _lifetime;
    private ManagedMqttClientOptions _options = new();
    private bool _started;
    private bool _stopping;

    // #6756. Guarded by _reconnectLock. _reconnecting is cleared by the reconnect loop itself rather than read off
    // Task.IsCompleted, so a drop that lands while a loop is finishing on what it saw as a live connection is never lost.
    // _establishedAt is the start of the last connection that succeeded, 0 once the reconnect loop has accounted for
    // its drop; the loop, not the disconnect handler, decides the back-off, so no path can reconnect ahead of it
    private bool _reconnecting;
    private bool _reconnectAgain;
    private long _establishedAt;
    private MqttClientDisconnectReason? _lastDisconnectReason;

    public ManagedMqttClient(IMqttClient client)
    {
        _client = client;
        _client.DisconnectedAsync += onClientDisconnectedAsync;
    }

    public event Func<MqttApplicationMessageReceivedEventArgs, Task> ApplicationMessageReceivedAsync
    {
        add => _client.ApplicationMessageReceivedAsync += value;
        remove => _client.ApplicationMessageReceivedAsync -= value;
    }

    public event Func<MqttClientConnectedEventArgs, Task> ConnectedAsync
    {
        add => _client.ConnectedAsync += value;
        remove => _client.ConnectedAsync -= value;
    }

    public event Func<MqttClientDisconnectedEventArgs, Task> DisconnectedAsync
    {
        add => _client.DisconnectedAsync += value;
        remove => _client.DisconnectedAsync -= value;
    }

    public bool IsConnected => _client.IsConnected;
    public IMqttClient InternalClient => _client;

    /// <summary>
    /// GH-6396. Runs before every connection attempt, the first one and each reconnect, so the CONNECT options can be
    /// refreshed; Wolverine uses it to put a current JWT into them
    /// </summary>
    internal Func<MqttClientOptions, CancellationToken, Task>? BeforeConnectAsync { get; set; }

    /// <summary>
    /// #6756. Where refused subscriptions and reconnect back-off are reported
    /// </summary>
    internal ILogger Logger { get; set; } = NullLogger.Instance;

    /// <summary>
    /// #6756. The topics the broker refused in its SUBACK the last time they were subscribed, with the reason code
    /// </summary>
    internal IReadOnlyDictionary<string, MqttClientSubscribeResultCode> RefusedSubscriptions => _refusedSubscriptions;

    public int PendingApplicationMessagesCount
    {
        get
        {
            lock (_pendingLock)
            {
                return _pendingMessages.Count;
            }
        }
    }

    internal string[] PendingTopics()
    {
        lock (_pendingLock)
        {
            return _pendingMessages.Select(x => x.Topic).ToArray();
        }
    }

    public async Task StartAsync(ManagedMqttClientOptions options)
    {
        _options = options;
        _stopping = false;
        _started = true;
        _lifetime = new CancellationTokenSource();
        lock (_reconnectLock)
        {
            _establishedAt = 0;
        }

        try
        {
            await ensureConnectedAsync(_lifetime.Token);
            await tryPublishQueuedMessagesAsync(_lifetime.Token);
        }
        catch
        {
            scheduleReconnect();
        }
    }

    public async Task StopAsync()
    {
        _stopping = true;
        _started = false;

        var lifetime = _lifetime;
        if (lifetime is not null)
        {
            await lifetime.CancelAsync();
        }

        if (_client.IsConnected)
        {
            await _client.DisconnectAsync(new MqttClientDisconnectOptions(), CancellationToken.None);
        }

        lifetime?.Dispose();
        _lifetime = null;
    }

    public Task PingAsync(CancellationToken cancellationToken = default)
    {
        return _client.PingAsync(cancellationToken);
    }

    public Task EnqueueAsync(ManagedMqttApplicationMessage message)
    {
        enqueue(message.ApplicationMessage);
        return publishQueuedMessagesAsync();
    }

    public Task EnqueueAsync(string topic, string payload, MqttQualityOfServiceLevel qualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce, bool retain = false)
    {
        var message = new MqttApplicationMessage
        {
            Topic = topic,
            PayloadSegment = Encoding.UTF8.GetBytes(payload),
            QualityOfServiceLevel = qualityOfServiceLevel,
            Retain = retain
        };

        enqueue(message);
        return publishQueuedMessagesAsync();
    }

    public async Task SubscribeAsync(string topic, MqttQualityOfServiceLevel qualityOfServiceLevel = MqttQualityOfServiceLevel.AtLeastOnce)
    {
        lock (_subscriptions)
        {
            _subscriptions[topic] = qualityOfServiceLevel;
        }

        if (!_client.IsConnected)
        {
            scheduleReconnect();
            return;
        }

        try
        {
            await subscribeAsync(topic, qualityOfServiceLevel, CancellationToken.None);
        }
        catch
        {
            scheduleReconnect();
        }
    }

    public void Dispose()
    {
        _stopping = true;
        _started = false;
        _lifetime?.Cancel();
        _lifetime?.Dispose();
        _client.DisconnectedAsync -= onClientDisconnectedAsync;
        _client.Dispose();
        _connectionLock.Dispose();
        _publishingLock.Dispose();
    }

    private void enqueue(MqttApplicationMessage message)
    {
        lock (_pendingLock)
        {
            if (_pendingMessages.Count >= _options.MaxPendingMessages)
            {
                throw new InvalidOperationException($"The managed MQTT client has reached the configured pending message limit of {_options.MaxPendingMessages}");
            }

            _pendingMessages.Enqueue(message);
        }
    }

    private async Task ensureConnectedAsync(CancellationToken cancellationToken)
    {
        if (_client.IsConnected)
        {
            return;
        }

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (!_client.IsConnected)
            {
                if (BeforeConnectAsync is { } prepare)
                {
                    await prepare(_options.ClientOptions, cancellationToken);
                }

                // #6756. Timed from before the attempt, because a broker that closes the connection straight after
                // CONNACK can raise the disconnect before ConnectAsync returns
                var attemptStartedAt = TimeProvider.System.GetTimestamp();
                lock (_reconnectLock)
                {
                    _lastDisconnectReason = null;
                }

                await _client.ConnectAsync(_options.ClientOptions, cancellationToken);

                lock (_reconnectLock)
                {
                    _establishedAt = attemptStartedAt;
                }
            }

            await restoreSubscriptionsAsync(cancellationToken);
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    private async Task publishQueuedMessagesAsync()
    {
        await tryPublishQueuedMessagesAsync(CancellationToken.None);
    }

    private async Task<bool> tryPublishQueuedMessagesAsync(CancellationToken cancellationToken)
    {
        if (!_started)
        {
            return true;
        }

        if (!_client.IsConnected)
        {
            scheduleReconnect();
            return false;
        }

        await _publishingLock.WaitAsync(cancellationToken);
        try
        {
            while (_client.IsConnected)
            {
                MqttApplicationMessage? message;
                lock (_pendingLock)
                {
                    if (_pendingMessages.Count == 0)
                    {
                        return true;
                    }

                    message = _pendingMessages.Peek();
                }

                try
                {
                    await _client.PublishAsync(message, cancellationToken);

                    lock (_pendingLock)
                    {
                        if (_pendingMessages.Count > 0 && ReferenceEquals(_pendingMessages.Peek(), message))
                        {
                            _pendingMessages.Dequeue();
                        }
                    }
                }
                catch
                {
                    scheduleReconnect();
                    return false;
                }
            }
        }
        finally
        {
            _publishingLock.Release();
        }

        scheduleReconnect();
        return false;
    }

    private async Task restoreSubscriptionsAsync(CancellationToken cancellationToken)
    {
        KeyValuePair<string, MqttQualityOfServiceLevel>[] subscriptions;
        lock (_subscriptions)
        {
            subscriptions = _subscriptions.ToArray();
        }

        foreach (var subscription in subscriptions)
        {
            await subscribeAsync(subscription.Key, subscription.Value, cancellationToken);
        }
    }

    private async Task subscribeAsync(string topic, MqttQualityOfServiceLevel qualityOfServiceLevel,
        CancellationToken cancellationToken)
    {
        var result = await _client.SubscribeAsync(topic, qualityOfServiceLevel, cancellationToken);

        // #6756. A broker refuses a subscription in the SUBACK, not with an exception, and one that refused it
        // because of a topic ACL may also close the connection without a DISCONNECT reason, so this is the only
        // place the refusal can be seen
        foreach (var item in result.Items)
        {
            recordSubscribeResult(topic, item.ResultCode, result.ReasonString);
        }
    }

    private void recordSubscribeResult(string topic, MqttClientSubscribeResultCode resultCode, string? reason)
    {
        if (resultCode is MqttClientSubscribeResultCode.GrantedQoS0 or MqttClientSubscribeResultCode.GrantedQoS1
            or MqttClientSubscribeResultCode.GrantedQoS2)
        {
            if (_refusedSubscriptions.TryRemove(topic, out _))
            {
                Logger.LogInformation("The MQTT broker granted the subscription to topic {TopicName} that it refused before",
                    topic);
            }

            return;
        }

        var previous = _refusedSubscriptions.TryGetValue(topic, out var code) ? code : (MqttClientSubscribeResultCode?)null;
        _refusedSubscriptions[topic] = resultCode;

        if (previous == resultCode)
        {
            Logger.LogDebug("The MQTT broker refused the subscription to topic {TopicName} again with {ReasonCode}",
                topic, resultCode);
            return;
        }

        Logger.LogWarning(
            "The MQTT broker refused the subscription to topic {TopicName} with reason code {ReasonCode} ({Reason}). Nothing is received from this topic. Check the topic permissions of this client on the broker",
            topic, resultCode, string.IsNullOrEmpty(reason) ? "no reason given" : reason);
    }

    private Task onClientDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        if (!_started || _stopping)
        {
            return Task.CompletedTask;
        }

        // #6756. Only for the back-off warning: a send can start the reconnect before this handler runs
        if (args.ClientWasConnected)
        {
            lock (_reconnectLock)
            {
                _lastDisconnectReason = args.Reason;
            }
        }

        scheduleReconnect();

        return Task.CompletedTask;
    }

    private void scheduleReconnect()
    {
        if (!_started || _stopping)
        {
            return;
        }

        lock (_reconnectLock)
        {
            if (_reconnecting)
            {
                _reconnectAgain = true;
                return;
            }

            startReconnect();
        }
    }

    // Under _reconnectLock
    private void startReconnect()
    {
        _reconnecting = true;
        _reconnectAgain = false;
        _ = Task.Run(reconnectAsync);
    }

    // #6756. A failed connection attempt is already paced by the reconnect loop. A connection the broker closed
    // soon after it was established was reconnected at once, so a broker that closes it on every SUBSCRIBE it
    // refuses was reconnected to several times a second, for ever
    private TimeSpan backoffAfterDrop()
    {
        TimeSpan lifetime;
        TimeSpan delay;
        int shortLivedConnections;
        MqttClientDisconnectReason? reason;
        lock (_reconnectLock)
        {
            if (_establishedAt == 0 || _client.IsConnected)
            {
                return TimeSpan.Zero;
            }

            lifetime = TimeProvider.System.GetElapsedTime(_establishedAt);
            _establishedAt = 0;
            delay = _backoff.DelayAfterDrop(lifetime, _options.AutoReconnectDelay);
            shortLivedConnections = _backoff.ShortLivedConnections;
            reason = _lastDisconnectReason;
        }

        if (delay > TimeSpan.Zero)
        {
            Logger.LogWarning(
                "The MQTT connection was closed ({Reason}) {Lifetime} after it was established, {Count} time(s) in a row. Waiting {Delay} before reconnecting. A broker that refuses a subscription may close the connection, and so does one that sees a second connection with the same ClientId: check for refused subscriptions, duplicate client ids and the broker's logs",
                reason?.ToString() ?? "reason not known yet", lifetime, shortLivedConnections, delay);
        }

        return delay;
    }

    private async Task reconnectAsync()
    {
        try
        {
            await reconnectUntilConnectedAsync();
        }
        finally
        {
            lock (_reconnectLock)
            {
                _reconnecting = false;
                if (_reconnectAgain && _started && !_stopping)
                {
                    startReconnect();
                }
            }
        }
    }

    private async Task reconnectUntilConnectedAsync()
    {
        var lifetime = _lifetime;
        if (lifetime is null)
        {
            return;
        }

        while (_started && !_stopping && !lifetime.IsCancellationRequested)
        {
            try
            {
                var backoff = backoffAfterDrop();
                if (backoff > TimeSpan.Zero)
                {
                    await Task.Delay(backoff, lifetime.Token);
                }

                await ensureConnectedAsync(lifetime.Token);
                var published = await tryPublishQueuedMessagesAsync(lifetime.Token);

                if (_client.IsConnected && published)
                {
                    return;
                }
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
            catch
            {
                // MQTTnet's managed client used to hide transient broker failures. Keep trying here as long as
                // the Wolverine transport is still running.
            }

            try
            {
                await Task.Delay(_options.AutoReconnectDelay, lifetime.Token);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                return;
            }
        }
    }
}

public static class MqttClientFactoryCompatibilityExtensions
{
    public static IManagedMqttClient CreateManagedMqttClient(this MqttClientFactory factory)
    {
        return new ManagedMqttClient(factory.CreateMqttClient());
    }

    public static IManagedMqttClient CreateManagedMqttClient(this MqttClientFactory factory, IMqttNetLogger logger)
    {
        return new ManagedMqttClient(factory.CreateMqttClient(logger));
    }
}
