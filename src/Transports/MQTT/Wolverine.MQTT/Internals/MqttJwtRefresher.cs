using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Extensions.ManagedClient;

namespace Wolverine.MQTT.Internals;

/// <summary>
/// GH-6396. What <see cref="MqttJwtRefresher"/> needs from a connection, so the refresh schedule and its failure
/// handling can be tested without a broker
/// </summary>
internal interface IMqttReauthenticationTarget
{
    bool IsConnected { get; }
    Task ReauthenticateAsync(byte[] token, CancellationToken cancellationToken);
}

internal sealed class ManagedClientReauthenticationTarget : IMqttReauthenticationTarget
{
    private readonly IManagedMqttClient _client;

    public ManagedClientReauthenticationTarget(IManagedMqttClient client)
    {
        _client = client;
    }

    public bool IsConnected => _client.IsConnected;

    public Task ReauthenticateAsync(byte[] token, CancellationToken cancellationToken)
    {
        return _client.InternalClient.SendEnhancedAuthenticationExchangeDataAsync(
            new MqttEnhancedAuthenticationExchangeData
            {
                AuthenticationData = token,
                ReasonCode = MQTTnet.Protocol.MqttAuthenticateReasonCode.ReAuthenticate
            }, cancellationToken);
    }
}

/// <summary>
/// GH-6396. Keeps the JWT of one MQTT connection fresh, for the default connection and for each broker-per-tenant
/// connection:
/// <list type="bullet">
/// <item>every <see cref="MqttJwtAuthenticationOptions.RefreshPeriod"/> while connected, a new token from
/// <see cref="MqttJwtAuthenticationOptions.GetTokenCallBack"/> is sent to the broker as an MQTT v5 re-authentication.
/// A failure is logged and retried with backoff, and the loop never ends on its own;</item>
/// <item>before every connection attempt, including the managed client's reconnects, a new token is put into the
/// CONNECT packet, so a reconnect never presents the token the transport started with.</item>
/// </list>
/// </summary>
internal sealed class MqttJwtRefresher
{
    /// <summary>
    /// Waits between attempts after a failed refresh, each capped at the refresh period. The last one repeats while
    /// the connection is up
    /// </summary>
    internal static readonly TimeSpan[] RetryDelays =
    [
        TimeSpan.FromSeconds(1),
        TimeSpan.FromSeconds(2),
        TimeSpan.FromSeconds(5),
        TimeSpan.FromSeconds(10),
        TimeSpan.FromSeconds(30)
    ];

    private readonly MqttJwtAuthenticationOptions _jwt;
    private readonly MqttClientOptions _clientOptions;
    private readonly IMqttReauthenticationTarget _target;
    private readonly ILogger _logger;
    private readonly string _connectionName;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _lock = new();
    private CancellationTokenSource? _cancellation;

    // Set when the transport fetched the startup token itself, so the first connection attempt does not ask the
    // callback a second time
    private bool _startupTokenApplied;
    private int _reauthentications;

    public MqttJwtRefresher(MqttJwtAuthenticationOptions jwt, MqttClientOptions clientOptions,
        IMqttReauthenticationTarget target, ILogger logger, string connectionName,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _jwt = jwt;
        _clientOptions = clientOptions;
        _target = target;
        _logger = logger;
        _connectionName = connectionName;
        _delay = delay ?? Task.Delay;
    }

    /// <summary>
    /// The refresh loop currently running, or a completed task
    /// </summary>
    internal Task Current { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// True while a refresh loop is running for a connected client
    /// </summary>
    internal bool IsRunning
    {
        get
        {
            lock (_lock)
            {
                return _cancellation is not null;
            }
        }
    }

    /// <summary>
    /// How many re-authentications the broker accepted
    /// </summary>
    internal int Reauthentications => Volatile.Read(ref _reauthentications);

    /// <summary>
    /// Fetch the startup token into the CONNECT options. A failure here fails the transport's startup, as before
    /// </summary>
    public async Task ApplyStartupTokenAsync()
    {
        await MqttTransport.ApplyJwtAuthenticationAsync(_clientOptions, _jwt);
        _startupTokenApplied = true;
    }

    /// <summary>
    /// Called by the managed client before each connection attempt: put a new token into the CONNECT options. If the
    /// callback fails, the attempt goes ahead with the last token, and the managed client retries the connection
    /// </summary>
    public async Task PrepareConnectAsync(MqttClientOptions options, CancellationToken cancellationToken)
    {
        options.AuthenticationMethod = _jwt.AuthenticationMethod;

        if (_startupTokenApplied)
        {
            _startupTokenApplied = false;
            return;
        }

        try
        {
            options.AuthenticationData = await _jwt.GetTokenCallBack().WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e,
                "Could not get a new JWT for the MQTT connection {Connection} before reconnecting; trying with the last token",
                _connectionName);
        }
    }

    /// <summary>
    /// Start re-authenticating on the period, replacing any earlier loop. Called when the client connects
    /// </summary>
    public void Start()
    {
        lock (_lock)
        {
            cancelCurrent();
            var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            // Read the token now: a Stop() before the task starts disposes the source
            var token = cancellation.Token;
            Current = Task.Run(() => RunAsync(token));
        }
    }

    /// <summary>
    /// Stop re-authenticating. Called when the client disconnects and on shutdown
    /// </summary>
    public void Stop()
    {
        lock (_lock)
        {
            cancelCurrent();
        }
    }

    private void cancelCurrent()
    {
        var cancellation = _cancellation;
        _cancellation = null;
        if (cancellation is null) return;

        try
        {
            cancellation.Cancel();
        }
        finally
        {
            cancellation.Dispose();
        }
    }

    /// <summary>
    /// The wait after the given number of consecutive failures: the retry delays, never longer than the refresh
    /// period, with the last one repeating
    /// </summary>
    internal static TimeSpan RetryDelay(int failures, TimeSpan refreshPeriod)
    {
        var delay = RetryDelays[Math.Clamp(failures - 1, 0, RetryDelays.Length - 1)];
        return delay < refreshPeriod ? delay : refreshPeriod;
    }

    internal async Task RunAsync(CancellationToken token)
    {
        var failures = 0;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await _delay(failures == 0 ? _jwt.RefreshPeriod : RetryDelay(failures, _jwt.RefreshPeriod), token);

                if (!_target.IsConnected)
                {
                    // Nothing to re-authenticate. The reconnect gets a new token in PrepareConnectAsync
                    failures = 0;
                    continue;
                }

                try
                {
                    var newToken = await _jwt.GetTokenCallBack().WaitAsync(token);
                    await _target.ReauthenticateAsync(newToken, token);

                    // A later reconnect presents at least this token
                    _clientOptions.AuthenticationData = newToken;
                    Interlocked.Increment(ref _reauthentications);

                    if (failures > 0)
                    {
                        _logger.LogInformation(
                            "Re-authenticated the MQTT connection {Connection} with a new JWT after {Failures} failed attempt(s)",
                            _connectionName, failures);
                    }

                    failures = 0;
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception e)
                {
                    failures++;
                    var retryIn = RetryDelay(failures, _jwt.RefreshPeriod);

                    if (failures < RetryDelays.Length)
                    {
                        _logger.LogWarning(e,
                            "Re-authenticating the MQTT connection {Connection} with a new JWT failed (attempt {Attempt}); retrying in {Delay}",
                            _connectionName, failures, retryIn);
                    }
                    else
                    {
                        _logger.LogError(e,
                            "Re-authenticating the MQTT connection {Connection} with a new JWT has failed {Attempts} times; Wolverine keeps retrying every {Delay} while connected",
                            _connectionName, failures, retryIn);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Disconnected or shutting down
        }
        catch (Exception e)
        {
            _logger.LogError(e, "The JWT refresh of the MQTT connection {Connection} stopped unexpectedly",
                _connectionName);
        }
    }
}
