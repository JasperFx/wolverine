using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Wolverine.RabbitMQ.Internal;

/// <summary>
/// GH-6395. The one thing <see cref="RabbitMqCredentialRefresher"/> needs from a connection, so the refresh schedule
/// and its failure handling can be tested without a broker
/// </summary>
internal interface ISecretRefreshTarget
{
    bool IsOpen { get; }
    Task UpdateSecretAsync(string newSecret, string reason, CancellationToken cancellationToken);
}

internal sealed class ConnectionSecretRefreshTarget : ISecretRefreshTarget
{
    private readonly IConnection _connection;

    public ConnectionSecretRefreshTarget(IConnection connection)
    {
        _connection = connection;
    }

    public bool IsOpen => _connection.IsOpen;

    public Task UpdateSecretAsync(string newSecret, string reason, CancellationToken cancellationToken)
    {
        return _connection.UpdateSecretAsync(newSecret, reason, cancellationToken);
    }
}

/// <summary>
/// An <see cref="ICredentialsProvider"/> over a delegate, for
/// <see cref="RabbitMqTransportExpression.UseCredentialsProvider(string, Func{CancellationToken, Task{Credentials}})"/>
/// </summary>
internal sealed class DelegateCredentialsProvider : ICredentialsProvider
{
    private readonly Func<CancellationToken, Task<Credentials>> _source;

    public DelegateCredentialsProvider(string name, Func<CancellationToken, Task<Credentials>> source)
    {
        Name = name;
        _source = source;
    }

    public string Name { get; }

    public Task<Credentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
    {
        return _source(cancellationToken);
    }
}

/// <summary>
/// GH-6395. Keeps the secret of one open Rabbit MQ connection fresh. A broker that authenticates with expiring tokens
/// (OAuth2, IAM) expects the client to pass a new token over the open connection with <c>update-secret</c> before the
/// old one runs out; the client's <see cref="ConnectionFactory.CredentialsProvider"/> on its own is only asked during a
/// handshake. Each <see cref="ConnectionMonitor"/> owns one of these and restarts it whenever its connection opens or
/// recovers.
/// </summary>
internal sealed class RabbitMqCredentialRefresher
{
    internal const string UpdateReason = "Wolverine refreshed expiring credentials";

    private readonly ICredentialsProvider _provider;
    private readonly RabbitMqCredentialRefreshOptions _options;
    private readonly ILogger _logger;
    private readonly ConnectionRole _role;
    private readonly TimeProvider _clock;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly object _lock = new();
    private CancellationTokenSource? _cancellation;

    // The secret this refresher last saw the connection use, when it was first seen and how long it was said to be
    // valid. Kept across restarts, so a recovery that authenticated with a token the provider had cached is scheduled
    // from when that token was issued rather than from the recovery.
    private KnownCredentials? _known;
    private int _secretsUpdated;

    public RabbitMqCredentialRefresher(ICredentialsProvider provider, RabbitMqCredentialRefreshOptions options,
        ILogger logger, ConnectionRole role, TimeProvider? clock = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _provider = provider;
        _options = options;
        _logger = logger;
        _role = role;
        _clock = clock ?? TimeProvider.System;
        _delay = delay ?? ((time, token) => Task.Delay(time, _clock, token));
    }

    /// <summary>
    /// The refresh loop currently running, or a completed task. For tests and orderly shutdown
    /// </summary>
    internal Task Current { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// How many times a new secret was accepted by <see cref="ISecretRefreshTarget.UpdateSecretAsync"/>
    /// </summary>
    internal int SecretsUpdated => Volatile.Read(ref _secretsUpdated);

    /// <summary>
    /// When the credentials in use were issued, as far as this refresher knows, and how long they were said to be valid
    /// </summary>
    internal (DateTimeOffset IssuedAt, TimeSpan? Lifetime)? CurrentLifetime =>
        _known is { } known ? (known.IssuedAt, known.Lifetime) : null;

    /// <summary>
    /// Start refreshing the secret of a connection that has just opened or recovered, replacing any earlier loop
    /// </summary>
    /// <param name="target">The open connection</param>
    /// <param name="authenticatedAt">
    /// No later than the connection's handshake: when Wolverine began opening it, or when it was lost before a
    /// recovery. The first refresh is scheduled from here
    /// </param>
    public void Start(ISecretRefreshTarget target, DateTimeOffset authenticatedAt)
    {
        lock (_lock)
        {
            cancelCurrent();
            var cancellation = new CancellationTokenSource();
            _cancellation = cancellation;
            // Read the token now: a Stop() before the task starts disposes the source
            var token = cancellation.Token;
            Current = Task.Run(() => RunAsync(target, authenticatedAt, token));
        }
    }

    /// <summary>
    /// Stop refreshing, for a connection that closed or is being disposed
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
    /// When the next refresh is due: <see cref="RabbitMqCredentialRefreshOptions.RefreshAtFractionOfLifetime"/> of the
    /// way through the credentials' lifetime, but never sooner than
    /// <see cref="RabbitMqCredentialRefreshOptions.MinimumRefreshInterval"/> from now
    /// </summary>
    internal static TimeSpan DelayUntilRefresh(DateTimeOffset issuedAt, TimeSpan lifetime, DateTimeOffset now,
        RabbitMqCredentialRefreshOptions options)
    {
        var due = issuedAt + TimeSpan.FromTicks((long)(lifetime.Ticks * options.RefreshAtFractionOfLifetime));
        var delay = due - now;
        return delay < options.MinimumRefreshInterval ? options.MinimumRefreshInterval : delay;
    }

    /// <summary>
    /// How long to wait after the provider handed back the secret the connection already has, which is what a
    /// provider that caches its token until it expires does: half the time left before the old secret expires, so the
    /// new one is picked up soon after the provider renews it
    /// </summary>
    internal static TimeSpan DelayWhileUnchanged(DateTimeOffset issuedAt, TimeSpan lifetime, DateTimeOffset now,
        RabbitMqCredentialRefreshOptions options)
    {
        var half = TimeSpan.FromTicks((issuedAt + lifetime - now).Ticks / 2);
        return half < options.MinimumRefreshInterval ? options.MinimumRefreshInterval : half;
    }

    /// <summary>
    /// The wait after the given number of consecutive failed attempts. The last delay repeats once they run out
    /// </summary>
    internal static TimeSpan RetryDelay(int failures, RabbitMqCredentialRefreshOptions options)
    {
        var delays = options.RetryDelays;
        return delays[Math.Clamp(failures - 1, 0, delays.Length - 1)];
    }

    internal async Task RunAsync(ISecretRefreshTarget target, DateTimeOffset authenticatedAt, CancellationToken token)
    {
        try
        {
            var known = await readCurrentCredentialsAsync(authenticatedAt, token);

            while (!token.IsCancellationRequested)
            {
                if (known.Lifetime is null)
                {
                    _logger.LogDebug(
                        "The credentials of the Rabbit MQ {Role} connection from provider {Provider} do not expire, so Wolverine does not refresh them",
                        _role, _provider.Name);
                    return;
                }

                var delay = DelayUntilRefresh(known.IssuedAt, known.Lifetime.Value, _clock.GetUtcNow(), _options);
                _logger.LogDebug("Refreshing the credentials of the Rabbit MQ {Role} connection in {Delay}", _role,
                    delay);
                await _delay(delay, token);

                var refreshed = await refreshAsync(target, known, token);
                if (refreshed is null) return;

                known = refreshed;
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Stopped because the connection closed, recovered or is being disposed
        }
        catch (Exception e)
        {
            _logger.LogError(e,
                "The credential refresh of the Rabbit MQ {Role} connection stopped unexpectedly. The connection's secret will not be refreshed until it is next recovered",
                _role);
        }
    }

    private async Task<KnownCredentials> readCurrentCredentialsAsync(DateTimeOffset authenticatedAt,
        CancellationToken token)
    {
        try
        {
            var credentials = await _provider.GetCredentialsAsync(token);
            var previous = _known;

            // The same secret as before means the provider handed the connection a cached token, issued no later
            // than when this refresher first saw it
            var known = previous is not null && previous.Secret == credentials.Password
                ? previous
                : new KnownCredentials(credentials.Password, authenticatedAt, credentials.ValidUntil);

            token.ThrowIfCancellationRequested();
            _known = known;
            return known;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            _logger.LogWarning(e,
                "Could not ask credentials provider {Provider} how long the credentials of the Rabbit MQ {Role} connection are valid; refreshing them now",
                _provider.Name, _role);

            // Nothing is known about the secret in use, so refresh as soon as allowed
            return new KnownCredentials(null, authenticatedAt, TimeSpan.Zero);
        }
    }

    /// <summary>
    /// Get the next credentials and pass them to the broker, retrying until that works or the connection closes.
    /// Returns null when the connection closed: its automatic recovery authenticates afresh through the same provider,
    /// and the monitor starts a new loop when it succeeds
    /// </summary>
    private async Task<KnownCredentials?> refreshAsync(ISecretRefreshTarget target, KnownCredentials current,
        CancellationToken token)
    {
        var failures = 0;
        var reportedUnchanged = false;

        while (true)
        {
            token.ThrowIfCancellationRequested();

            if (!target.IsOpen)
            {
                _logger.LogInformation(
                    "The Rabbit MQ {Role} connection is closed, so Wolverine does not refresh its credentials. The client's automatic recovery reconnects with new credentials from provider {Provider}, and Wolverine resumes refreshing then",
                    _role, _provider.Name);
                return null;
            }

            var fetchedAt = _clock.GetUtcNow();
            TimeSpan wait;

            try
            {
                var credentials = await _provider.GetCredentialsAsync(token);

                if (current.Secret is not null && current.Secret == credentials.Password)
                {
                    // Sending the same token again would not extend anything: the broker reads the expiry from the
                    // token itself. Wait for the provider to renew it
                    wait = DelayWhileUnchanged(current.IssuedAt, current.Lifetime!.Value, fetchedAt, _options);

                    if (!reportedUnchanged && fetchedAt >= current.IssuedAt + current.Lifetime.Value)
                    {
                        reportedUnchanged = true;
                        _logger.LogWarning(
                            "Credentials provider {Provider} still returns the credentials the Rabbit MQ {Role} connection authenticated with, although they were due to expire at {Expiry}. Wolverine keeps asking every {Delay}",
                            _provider.Name, _role, current.IssuedAt + current.Lifetime.Value, wait);
                    }
                    else
                    {
                        _logger.LogDebug(
                            "Credentials provider {Provider} has not renewed the credentials of the Rabbit MQ {Role} connection yet; asking again in {Delay}",
                            _provider.Name, _role, wait);
                    }
                }
                else
                {
                    await target.UpdateSecretAsync(credentials.Password, UpdateReason, token);

                    var next = new KnownCredentials(credentials.Password, fetchedAt, credentials.ValidUntil);
                    _known = next;
                    Interlocked.Increment(ref _secretsUpdated);

                    if (failures > 0)
                    {
                        _logger.LogInformation(
                            "Refreshed the credentials of the Rabbit MQ {Role} connection after {Failures} failed attempt(s); they are valid for {Lifetime}",
                            _role, failures, credentials.ValidUntil);
                    }
                    else
                    {
                        _logger.LogInformation(
                            "Refreshed the credentials of the Rabbit MQ {Role} connection; they are valid for {Lifetime}",
                            _role, credentials.ValidUntil);
                    }

                    return next;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception e)
            {
                failures++;
                wait = RetryDelay(failures, _options);

                if (failures < _options.RetryDelays.Length)
                {
                    _logger.LogWarning(e,
                        "Refreshing the credentials of the Rabbit MQ {Role} connection failed (attempt {Attempt}); retrying in {Delay}",
                        _role, failures, wait);
                }
                else
                {
                    _logger.LogError(e,
                        "Refreshing the credentials of the Rabbit MQ {Role} connection has failed {Attempts} times. Wolverine keeps retrying every {Delay} while the connection is open; if the broker closes it, the client's automatic recovery reconnects with new credentials from provider {Provider}",
                        _role, failures, wait, _provider.Name);
                }
            }

            await _delay(wait, token);
        }
    }

    private sealed record KnownCredentials(string? Secret, DateTimeOffset IssuedAt, TimeSpan? Lifetime);
}
