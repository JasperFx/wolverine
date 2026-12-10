using JasperFx.Core;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using RabbitMQ.Client;
using Shouldly;
using Wolverine.RabbitMQ.Internal;
using Xunit;

namespace Wolverine.RabbitMQ.Tests.Internals;

/// <summary>
/// GH-6395. The schedule and failure handling of <see cref="RabbitMqCredentialRefresher"/>, against a fake credentials
/// provider and a fake connection, on virtual time: every wait the refresher asks for is recorded and moves the clock
/// on by that much, and the run is stopped after a set number of waits.
/// </summary>
public class credential_refresh_scheduling_6395
{
    private static readonly DateTimeOffset Start = new(2026, 12, 10, 9, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private readonly RabbitMqCredentialRefreshOptions _options = new();
    private readonly FakeTarget _target = new();
    private readonly List<TimeSpan> _waits = [];

    [Fact]
    public void the_first_refresh_is_due_80_percent_into_the_lifetime()
    {
        RabbitMqCredentialRefresher.DelayUntilRefresh(Start, 1.Hours(), Start, _options)
            .ShouldBe(48.Minutes());

        // Measured from when the credentials were issued, not from now
        RabbitMqCredentialRefresher.DelayUntilRefresh(Start, 1.Hours(), Start.AddMinutes(40), _options)
            .ShouldBe(8.Minutes());
    }

    [Fact]
    public void the_refresh_point_is_configurable()
    {
        _options.RefreshAtFractionOfLifetime = 0.5;
        RabbitMqCredentialRefresher.DelayUntilRefresh(Start, 1.Hours(), Start, _options)
            .ShouldBe(30.Minutes());
    }

    [Fact]
    public void a_refresh_that_is_already_due_waits_the_minimum_interval()
    {
        RabbitMqCredentialRefresher.DelayUntilRefresh(Start, 10.Minutes(), Start.AddMinutes(30), _options)
            .ShouldBe(_options.MinimumRefreshInterval);

        RabbitMqCredentialRefresher.DelayUntilRefresh(Start, TimeSpan.Zero, Start, _options)
            .ShouldBe(_options.MinimumRefreshInterval);
    }

    [Fact]
    public void failures_back_off_on_the_retry_delays_and_then_repeat_the_last_one()
    {
        var delays = Enumerable.Range(1, 8).Select(x => RabbitMqCredentialRefresher.RetryDelay(x, _options)).ToArray();

        delays.ShouldBe([1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 30.Seconds(), 30.Seconds(), 30.Seconds(), 30.Seconds()]);
    }

    [Fact]
    public void an_unchanged_secret_is_asked_for_again_after_half_the_time_left()
    {
        RabbitMqCredentialRefresher.DelayWhileUnchanged(Start, 10.Minutes(), Start.AddMinutes(8), _options)
            .ShouldBe(1.Minutes());

        RabbitMqCredentialRefresher.DelayWhileUnchanged(Start, 10.Minutes(), Start.AddMinutes(11), _options)
            .ShouldBe(_options.MinimumRefreshInterval);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(1.5)]
    [InlineData(-0.2)]
    public void the_refresh_point_must_be_inside_the_lifetime(double fraction)
    {
        var options = new RabbitMqCredentialRefreshOptions { RefreshAtFractionOfLifetime = fraction };
        Should.Throw<ArgumentOutOfRangeException>(() => options.AssertValid());
    }

    [Fact]
    public void retry_delays_cannot_be_empty()
    {
        var options = new RabbitMqCredentialRefreshOptions { RetryDelays = [] };
        Should.Throw<ArgumentOutOfRangeException>(() => options.AssertValid());
    }

    [Fact]
    public async Task credentials_without_an_expiry_are_never_refreshed()
    {
        var provider = new FakeProvider(_ => new Credentials("fake", "guest", "guest", null));

        await runAsync(provider, maxWaits: 5);

        provider.Calls.ShouldBe(1);
        _waits.ShouldBeEmpty();
        _target.Updates.ShouldBeEmpty();
    }

    [Fact]
    public async Task expiring_credentials_are_refreshed_on_the_open_connection_before_they_expire()
    {
        var provider = new FakeProvider(call => token(call, 10.Minutes()));

        var refresher = await runAsync(provider, maxWaits: 3);

        // Each refresh is 80% into the lifetime of the token before it
        _waits.ShouldBe([8.Minutes(), 8.Minutes(), 8.Minutes()]);
        _target.Updates.ShouldBe([
            ("token-2", Start.AddMinutes(8)),
            ("token-3", Start.AddMinutes(16))
        ]);
        refresher.SecretsUpdated.ShouldBe(2);
    }

    [Fact]
    public async Task the_next_refresh_follows_the_lifetime_of_the_new_credentials()
    {
        var provider = new FakeProvider(call => call == 1 ? token(call, 10.Minutes()) : token(call, 1.Hours()));

        await runAsync(provider, maxWaits: 2);

        _waits.ShouldBe([8.Minutes(), 48.Minutes()]);
    }

    [Fact]
    public async Task refreshing_stops_once_the_provider_hands_out_credentials_that_do_not_expire()
    {
        var provider = new FakeProvider(call => call == 1
            ? token(call, 10.Minutes())
            : new Credentials("fake", "user", "token-" + call, null));

        await runAsync(provider, maxWaits: 5);

        _waits.ShouldBe([8.Minutes()]);
        _target.Updates.Select(x => x.Secret).ShouldBe(["token-2"]);
    }

    [Fact]
    public async Task a_failed_update_is_retried_with_backoff()
    {
        var provider = new FakeProvider(call => token(call, 10.Minutes()));
        _target.FailuresBeforeSuccess = 2;

        await runAsync(provider, maxWaits: 4);

        _waits.ShouldBe([8.Minutes(), 1.Seconds(), 2.Seconds(), 8.Minutes()]);
        _target.Attempts.ShouldBe(3);
        _target.Updates.Count.ShouldBe(1);

        // The next refresh is scheduled from the attempt that worked
        _target.Updates.Single().At.ShouldBe(Start.AddMinutes(8).AddSeconds(3));
    }

    [Fact]
    public async Task a_provider_that_keeps_failing_is_retried_at_the_last_delay_while_the_connection_is_open()
    {
        var provider = new FakeProvider(call =>
            call == 1 ? token(call, 10.Minutes()) : throw new InvalidOperationException("identity provider is down"));

        await runAsync(provider, maxWaits: 9);

        _waits.ShouldBe([
            8.Minutes(), 1.Seconds(), 2.Seconds(), 5.Seconds(), 10.Seconds(), 30.Seconds(), 30.Seconds(),
            30.Seconds(), 30.Seconds()
        ]);
        _target.Updates.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_closed_connection_is_left_to_automatic_recovery()
    {
        var provider = new FakeProvider(call => token(call, 10.Minutes()));
        _target.IsOpen = false;

        await runAsync(provider, maxWaits: 5);

        // Waited for the refresh point, found the connection closed and stopped: the recovery's handshake gets new
        // credentials from the provider and the monitor starts a new loop
        _waits.ShouldBe([8.Minutes()]);
        _target.Updates.ShouldBeEmpty();
        provider.Calls.ShouldBe(1);
    }

    [Fact]
    public async Task the_connection_closing_while_retrying_stops_the_retries()
    {
        var provider = new FakeProvider(call => token(call, 10.Minutes()));
        _target.FailuresBeforeSuccess = 100;
        _target.CloseAfterAttempts = 2;

        await runAsync(provider, maxWaits: 10);

        _waits.ShouldBe([8.Minutes(), 1.Seconds(), 2.Seconds()]);
        _target.Attempts.ShouldBe(2);
    }

    [Fact]
    public async Task a_provider_that_still_has_the_old_token_is_asked_again_without_resending_it()
    {
        // A provider that caches its token until it expires: the same secret at the 8 and 9 minute marks, a new one
        // at 9.5 minutes
        var provider = new FakeProvider(_ =>
        {
            var elapsed = _clock.GetUtcNow() - Start;
            return elapsed < TimeSpan.FromMinutes(9.5)
                ? new Credentials("fake", "user", "token-1", 10.Minutes())
                : new Credentials("fake", "user", "token-2", 10.Minutes());
        });

        await runAsync(provider, maxWaits: 4);

        _waits.ShouldBe([8.Minutes(), 1.Minutes(), 30.Seconds(), 8.Minutes()]);
        _target.Updates.ShouldBe([("token-2", Start.AddMinutes(9.5))]);
    }

    [Fact]
    public async Task a_recovery_with_a_cached_token_is_scheduled_from_when_that_token_was_first_seen()
    {
        var provider = new FakeProvider(_ => new Credentials("fake", "user", "token-1", 10.Minutes()));
        var refresher = buildRefresher(provider);

        // The first connection authenticates at the start and is lost five minutes later
        await runAsync(refresher, Start, maxWaits: 1);
        _waits.ShouldBe([8.Minutes()]);

        // The recovered connection authenticated with the provider's cached token, so its refresh is still due eight
        // minutes after the start, not eight minutes after the recovery
        _clock.SetUtcNow(Start.AddMinutes(5));
        _waits.Clear();
        await runAsync(refresher, Start.AddMinutes(5), maxWaits: 1);

        _waits.ShouldBe([3.Minutes()]);
        refresher.CurrentLifetime!.Value.IssuedAt.ShouldBe(Start);
    }

    [Fact]
    public async Task a_recovery_with_a_new_token_is_scheduled_from_the_recovery()
    {
        var provider = new FakeProvider(call => token(call, 10.Minutes()));
        var refresher = buildRefresher(provider);

        await runAsync(refresher, Start, maxWaits: 1);

        _clock.SetUtcNow(Start.AddMinutes(5));
        _waits.Clear();
        await runAsync(refresher, Start.AddMinutes(5), maxWaits: 1);

        _waits.ShouldBe([8.Minutes()]);
    }

    [Fact]
    public async Task credentials_whose_lifetime_cannot_be_read_are_refreshed_straight_away()
    {
        var provider = new FakeProvider(call =>
            call == 1 ? throw new InvalidOperationException("not yet") : token(call, 10.Minutes()));

        await runAsync(provider, maxWaits: 2);

        _waits.ShouldBe([_options.MinimumRefreshInterval, 8.Minutes()]);
        _target.Updates.Select(x => x.Secret).ShouldBe(["token-2"]);
    }

    [Fact]
    public async Task stopping_the_refresher_ends_the_loop()
    {
        var provider = new FakeProvider(call => token(call, 10.Minutes()));
        var refresher = new RabbitMqCredentialRefresher(provider, _options, NullLogger.Instance,
            ConnectionRole.Listening, _clock, (time, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));

        refresher.Start(_target, Start);
        await waitUntilAsync(() => provider.Calls == 1);

        refresher.Stop();

        await refresher.Current.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);
        _target.Updates.ShouldBeEmpty();
    }

    [Fact]
    public async Task stopping_straight_after_starting_never_faults_the_loop()
    {
        // GH-6396 found this in the MQTT copy of the refresher: the loop read the cancellation token inside
        // Task.Run, so a Stop() before the task started made it throw ObjectDisposedException
        var provider = new FakeProvider(call => token(call, 10.Minutes()));
        var refresher = new RabbitMqCredentialRefresher(provider, _options, NullLogger.Instance,
            ConnectionRole.Listening, _clock, (time, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));

        for (var i = 0; i < 50; i++)
        {
            refresher.Start(_target, Start);
            refresher.Stop();

            await refresher.Current.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task starting_again_replaces_the_running_loop()
    {
        var provider = new FakeProvider(call => token(call, 10.Minutes()));
        var refresher = new RabbitMqCredentialRefresher(provider, _options, NullLogger.Instance,
            ConnectionRole.Sending, _clock, (time, token) => Task.Delay(Timeout.InfiniteTimeSpan, token));

        refresher.Start(_target, Start);
        await waitUntilAsync(() => provider.Calls == 1);
        var first = refresher.Current;

        refresher.Start(_target, Start);

        await first.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);
        refresher.Current.IsCompleted.ShouldBeFalse();

        refresher.Stop();
        await refresher.Current.WaitAsync(5.Seconds(), TestContext.Current.CancellationToken);
    }

    private static Credentials token(int call, TimeSpan lifetime)
    {
        return new Credentials("fake", "user", "token-" + call, lifetime);
    }

    private RabbitMqCredentialRefresher buildRefresher(FakeProvider provider)
    {
        return new RabbitMqCredentialRefresher(provider, _options, NullLogger.Instance, ConnectionRole.Listening,
            _clock, (time, token) => virtualDelay(time, token));
    }

    private int _maxWaits;
    private CancellationTokenSource _stop = new();

    private async Task virtualDelay(TimeSpan time, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        _waits.Add(time);

        if (_waits.Count >= _maxWaits)
        {
            // Stop the run here, the way a closing connection or shutdown would
            await _stop.CancelAsync();
            token.ThrowIfCancellationRequested();
        }

        _clock.Advance(time);
    }

    private Task<RabbitMqCredentialRefresher> runAsync(FakeProvider provider, int maxWaits)
    {
        return runAsync(buildRefresher(provider), Start, maxWaits);
    }

    private async Task<RabbitMqCredentialRefresher> runAsync(RabbitMqCredentialRefresher refresher,
        DateTimeOffset authenticatedAt, int maxWaits)
    {
        _maxWaits = _waits.Count + maxWaits;
        _stop = new CancellationTokenSource();

        await refresher.RunAsync(_target, authenticatedAt, _stop.Token).WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
        return refresher;
    }

    private static async Task waitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(5);
        while (!condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        condition().ShouldBeTrue();
    }

    internal class FakeProvider : ICredentialsProvider
    {
        private readonly Func<int, Credentials> _source;
        private int _calls;

        public FakeProvider(Func<int, Credentials> source)
        {
            _source = source;
        }

        public int Calls => Volatile.Read(ref _calls);

        public string Name => "fake";

        public Task<Credentials> GetCredentialsAsync(CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            return Task.FromResult(_source(call));
        }
    }

    internal class FakeTarget : ISecretRefreshTarget
    {
        public bool IsOpen { get; set; } = true;
        public int FailuresBeforeSuccess { get; set; }
        public int? CloseAfterAttempts { get; set; }
        public int Attempts { get; private set; }
        public FakeTimeProvider? Clock { get; set; }
        public List<(string Secret, DateTimeOffset At)> Updates { get; } = [];

        public Task UpdateSecretAsync(string newSecret, string reason, CancellationToken cancellationToken)
        {
            Attempts++;
            reason.ShouldBe(RabbitMqCredentialRefresher.UpdateReason);

            if (Attempts == CloseAfterAttempts)
            {
                IsOpen = false;
            }

            if (Attempts <= FailuresBeforeSuccess)
            {
                throw new InvalidOperationException("update-secret was refused");
            }

            Updates.Add((newSecret, Clock!.GetUtcNow()));
            return Task.CompletedTask;
        }
    }

    public credential_refresh_scheduling_6395()
    {
        _target.Clock = _clock;
    }
}
