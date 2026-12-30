using JasperFx.Core;
using Microsoft.Extensions.Logging;

namespace Wolverine.Transports;

/// <summary>
///     A shared, managed background receive loop for polling-style listeners (SQS, Kafka, Redis, the database queue
///     transports, …). It owns the loop <see cref="Task"/> and standardizes the behavior every hand-rolled listener
///     loop used to re-implement (divergently): cancellation, per-iteration try/catch → log → exponential backoff →
///     continue, an idle delay when an iteration finds no work, a heartbeat timestamp, fault detection, and safe
///     async teardown. The heartbeat + fault state are surfaced through <see cref="IReportReceiveLoopHealth"/> so an
///     external monitor can see a loop that has faulted or hung — the gap that connection state alone can't (GH-3236).
/// </summary>
public sealed class BackgroundReceiveLoop : IAsyncDisposable, IReportReceiveLoopHealth
{
    // One iteration of the loop. Returns true when it did work (received/processed messages), false when idle —
    // an idle iteration is followed by IdleDelay so a quiet queue isn't hot-polled.
    private readonly Func<CancellationToken, Task<bool>> _iteration;
    private readonly TimeSpan _idleDelay;
    private readonly ILogger _logger;
    private readonly Uri _uri;
    private readonly CancellationTokenSource _cancellation;
    private readonly SemaphoreSlim _wakeSignal = new(0, 1);
    private readonly ReceivePause _pause = new();
    private static readonly TimeSpan PausedHeartbeatInterval = 1.Seconds();

    private Task? _task;
    private volatile int _consecutiveFailures;
    private long _lastActivityTicks;
    private volatile ReceiveLoopStatus _status = ReceiveLoopStatus.NotStarted;

    /// <summary>
    /// GH-4215. Optional classification of a failure as "the broker entity this loop reads from does not exist".
    /// Null by default, which keeps the pre-existing behaviour: every failure is a transient one worth retrying
    /// at the same cadence.
    ///
    /// <para>
    /// A missing entity is not transient in the way a socket blip is. Retrying the receive cannot bring the
    /// queue back, so before this the loop retried once a second forever -- ~23 error lines per second across a
    /// fleet, 180MB of stdout in 45 minutes, and a listener that never consumed again until the host restarted.
    /// </para>
    /// </summary>
    public Func<Exception, bool>? IsEntityMissing { get; init; }

    /// <summary>
    /// GH-6803. Optional classification of a failure as "the credentials this loop reads with are not allowed to":
    /// an ACL or IAM refusal that no retry can fix until someone grants the permission. Such a failure moves the loop
    /// to <see cref="ReceiveLoopStatus.NotAuthorized" />, waits from <see cref="FirstNotAuthorizedDelay" /> doubling up
    /// to <see cref="MaximumNotAuthorizedDelay" /> between attempts (Kafka's curve, GH-6128), and is logged on the
    /// first failure and every <see cref="NotAuthorizedLogInterval" />th after it rather than at Error once a second
    /// for the life of the process. An <see cref="UnauthorizedAccessException" /> anywhere in the exception chain is
    /// always classified this way; this adds a transport's own error codes.
    /// </summary>
    public Func<Exception, bool>? IsNotAuthorized { get; init; }

    /// <summary>GH-6803. The first wait after a failure classified as not authorized</summary>
    public static readonly TimeSpan FirstNotAuthorizedDelay = 5.Seconds();

    /// <summary>GH-6803. The longest wait between attempts while the loop is not authorized</summary>
    public static readonly TimeSpan MaximumNotAuthorizedDelay = 2.Minutes();

    /// <summary>GH-6803. A not-authorized streak is logged on its first failure and on every this-many-th after it</summary>
    public const int NotAuthorizedLogInterval = 10;

    /// <summary>
    /// GH-4215. Optional re-declare step, run when <see cref="IsEntityMissing"/> classifies a failure. This is
    /// what actually heals the loop: the application already knows how to declare the entity, because
    /// AutoProvision declared it at startup -- nothing simply re-ran that after startup. Transports should wire
    /// this to the endpoint's own <c>SetupAsync</c>, and only when the endpoint was auto-provisioned: re-creating
    /// an entity the application did not create is not Wolverine's call to make.
    /// </summary>
    public Func<CancellationToken, Task>? RedeclareAsync { get; init; }

    /// <summary>
    /// GH-6218. Optional classification of a failure thrown after the loop was cancelled as that cancellation,
    /// for a driver that reports a call cancelled mid-flight as its own exception rather than an
    /// <see cref="OperationCanceledException"/> (SqlClient throws a <c>SqlException</c>, "Operation cancelled by
    /// user."). Only consulted once the loop's token is cancelled, so a real failure is still logged and retried.
    /// </summary>
    public Func<Exception, bool>? IsCancellation { get; init; }

    /// <summary>
    /// GH-6180. The clock the failure backoff waits on. A test seam: a test moves a fake clock past the backoff
    /// instead of waiting it out in real time.
    /// </summary>
    internal TimeProvider Clock { get; init; } = TimeProvider.System;

    public BackgroundReceiveLoop(Uri uri, ILogger logger, Func<CancellationToken, Task<bool>> iteration,
        CancellationToken parentToken, TimeSpan? idleDelay = null)
    {
        _uri = uri ?? throw new ArgumentNullException(nameof(uri));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _iteration = iteration ?? throw new ArgumentNullException(nameof(iteration));
        _idleDelay = idleDelay ?? IdleDelays.Default;
        _cancellation = CancellationTokenSource.CreateLinkedTokenSource(parentToken);
    }

    /// <summary>The linked cancellation token that ends the loop. Use it for the iteration's own awaits.</summary>
    public CancellationToken Token => _cancellation.Token;

    public int ConsecutiveFailures => _consecutiveFailures;

    /// <summary>
    /// GH-7118. Start no more iterations until <see cref="Resume"/>. An iteration that is already running finishes, so a
    /// receive that is under way can still bring in one more batch
    /// </summary>
    internal void Pause() => _pause.Pause();

    /// <summary>GH-7118. Carry on after <see cref="Pause"/></summary>
    internal void Resume() => _pause.Resume();

    /// <summary>
    ///     Wake an idle polling loop so it can check for work immediately. Multiple wakeups are
    ///     coalesced because the signal only means "check the queue", not that one message exists.
    /// </summary>
    public void Wake()
    {
        try
        {
            if (_wakeSignal.CurrentCount == 0)
            {
                _wakeSignal.Release();
            }
        }
        catch (SemaphoreFullException)
        {
            // There is already a pending wakeup.
        }
        catch (ObjectDisposedException)
        {
            // A late notification raced with listener teardown.
        }
    }

    /// <summary>
    /// Wait for a wakeup signal or the specified delay, whichever comes first. A wakeup is consumed
    /// by this call, so the receive loop can use the same signal to interrupt work pacing.
    /// </summary>
    /// <returns><see langword="true"/> if a wakeup was consumed; otherwise, <see langword="false"/>.</returns>
    public Task<bool> WaitForWakeupOrTimeoutAsync(TimeSpan delay, CancellationToken cancellationToken)
    {
        return _wakeSignal.WaitAsync(delay, cancellationToken);
    }

    /// <summary>
    /// GH-6777. The pause between two full batches, through <see cref="FullBatchPacing" />: none while the receiver
    /// holds no more than <see cref="BufferingLimits.Restart" /> messages, otherwise until the handlers catch up,
    /// for at most <see cref="FullBatchPacing.MaximumPause" />. A wakeup ends it at once.
    /// </summary>
    public Task PaceAfterFullBatchAsync(IReceiver receiver, BufferingLimits limits,
        CancellationToken cancellationToken)
    {
        return FullBatchPacing.PaceAfterFullBatchAsync(receiver, limits, WaitForWakeupOrTimeoutAsync,
            cancellationToken);
    }

    public ReceiveLoopStatus ReceiveLoopStatus => _status;

    public DateTimeOffset? LastReceiveLoopActivityAt
    {
        get
        {
            var ticks = Interlocked.Read(ref _lastActivityTicks);
            return ticks == 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        }
    }

    /// <summary>Start iterating on a background task. Idempotent — a second call is a no-op.</summary>
    public void Start()
    {
        if (_task != null)
        {
            return;
        }

        _status = ReceiveLoopStatus.Running;

        _task = Task.Run(runAsync, _cancellation.Token);
    }

    private async Task runAsync()
    {
        try
        {
            while (!_cancellation.IsCancellationRequested && await runOnceAsync().ConfigureAwait(false))
            {
            }

            _status = ReceiveLoopStatus.Stopped;
        }
        catch (OperationCanceledException)
        {
            _status = ReceiveLoopStatus.Stopped;
        }
        catch (Exception e)
        {
            markFaulted(e);
        }
    }

    // One pass of the loop: the iteration, then the idle wait or the failure backoff that follows it. Returns false
    // once the loop has been cancelled and should stop.
    private async Task<bool> runOnceAsync()
    {
        // Heartbeat: bump before each iteration so a hung iteration shows a stale timestamp.
        stampActivity();

        try
        {
            if (_pause.IsPaused)
            {
                await _pause.WaitWhilePausedAsync(stampActivity, PausedHeartbeatInterval, _cancellation.Token)
                    .ConfigureAwait(false);
            }

            var didWork = await _iteration(_cancellation.Token).ConfigureAwait(false);
            _consecutiveFailures = 0;

            // GH-4215: a successful iteration clears an EntityMissing streak, so a loop that healed
            // reports Running again rather than staying stuck on the diagnosis that got it there. GH-6803: the same
            // for a NotAuthorized streak, once someone granted the permission
            if (_status is ReceiveLoopStatus.EntityMissing or ReceiveLoopStatus.NotAuthorized)
            {
                _status = ReceiveLoopStatus.Running;
                _logger.LogInformation("The receive loop for {Uri} is consuming again", _uri);
            }

            if (!didWork)
            {
                await WaitForWakeupOrTimeoutAsync(_idleDelay, _cancellation.Token).ConfigureAwait(false);
            }
        }
        catch (Exception e) when (_cancellation.IsCancellationRequested &&
                                  (e is OperationCanceledException || (IsCancellation?.Invoke(e) ?? false)))
        {
            return false;
        }
        catch (Exception e)
        {
            var failures = Interlocked.Increment(ref _consecutiveFailures);
            var entityMissing = IsEntityMissing?.Invoke(e) ?? false;
            var notAuthorized = !entityMissing && isNotAuthorized(e);

            if (notAuthorized)
            {
                if (_status != ReceiveLoopStatus.NotAuthorized)
                {
                    // A new streak of refusals: count its attempts from here, so the back-off starts at its floor
                    _notAuthorizedFailures = 0;
                }

                _status = ReceiveLoopStatus.NotAuthorized;
                var refusals = ++_notAuthorizedFailures;

                // GH-6803: the first refusal of a streak at Error, then every NotAuthorizedLogInterval-th at Warning,
                // which with the back-off below is one line every 20 minutes or so for a lasting refusal
                if (refusals == 1)
                {
                    _logger.LogError(e,
                        "The receive loop for {Uri} is not authorized to read from its broker entity or table. Retrying from {FirstDelay} up to every {MaximumDelay} until the permission is granted",
                        _uri, FirstNotAuthorizedDelay, MaximumNotAuthorizedDelay);
                }
                else if (refusals % NotAuthorizedLogInterval == 0)
                {
                    _logger.LogWarning(e,
                        "The receive loop for {Uri} is still not authorized to read from its broker entity or table (refused attempts: {Count})",
                        _uri, refusals);
                }
            }
            else if (entityMissing)
            {
                _status = ReceiveLoopStatus.EntityMissing;

                // GH-4215: logged on the first failure of a streak and then every 60th, rather than every
                // iteration. The old behaviour drowned out everything else the host logged, which is its
                // own outage on top of the one being reported.
                if (failures == 1 || failures % 60 == 0)
                {
                    _logger.LogWarning(e,
                        "The broker entity for {Uri} does not exist (consecutive failures: {Count}). Retrying the receive cannot succeed until it is re-declared.",
                        _uri, failures);
                }

                await tryRedeclareAsync().ConfigureAwait(false);
            }
            else
            {
                _logger.LogError(e,
                    "Error in the receive loop for {Uri} (consecutive failures: {Count}); backing off and retrying",
                    _uri, failures);
            }

            try
            {
                var delay = notAuthorized
                    ? NotAuthorizedBackoff(_notAuthorizedFailures)
                    : backoffFor(failures, entityMissing);

                await Task.Delay(delay, Clock, _cancellation.Token)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return true;
    }

    // wall clock: liveness of real I/O, read by health monitoring and idle-sender cleanup on the real clock
    private void stampActivity() => Interlocked.Exchange(ref _lastActivityTicks, DateTimeOffset.UtcNow.Ticks);

    private int _notAuthorizedFailures;

    private bool isNotAuthorized(Exception e)
    {
        if (IsNotAuthorized?.Invoke(e) ?? false) return true;

        for (var inner = e; inner != null; inner = inner.InnerException)
        {
            if (inner is UnauthorizedAccessException) return true;
        }

        return false;
    }

    /// <summary>
    /// GH-6803. The wait before the next attempt after the <paramref name="refusals" />th refusal in a row: 5 seconds,
    /// doubling, at most 2 minutes
    /// </summary>
    public static TimeSpan NotAuthorizedBackoff(int refusals)
    {
        var delay = FirstNotAuthorizedDelay * Math.Pow(2, Math.Clamp(refusals - 1, 0, 10));
        return delay < MaximumNotAuthorizedDelay ? delay : MaximumNotAuthorizedDelay;
    }

    private void markFaulted(Exception e)
    {
        // The loop scaffolding itself fell over — this is the silent-death case GH-3236 exists to surface.
        _status = ReceiveLoopStatus.Faulted;
        _logger.LogError(e, "The receive loop for {Uri} terminated unexpectedly and is no longer consuming", _uri);
    }

    // Mirrors the historical SQS backoff curve: a gentle ramp, capped at one second.
    // GH-4215: a missing entity gets a far longer floor than a transient blip. Retrying the receive cannot
    // succeed until something re-declares, so a one-second cadence buys nothing and costs a log storm.
    private static TimeSpan backoffFor(int failures, bool entityMissing)
    {
        if (entityMissing) return 5.Seconds();

        return failures > 5 ? 1.Seconds() : (failures * 100).Milliseconds();
    }

    private async Task tryRedeclareAsync()
    {
        if (RedeclareAsync == null) return;

        try
        {
            await RedeclareAsync(_cancellation.Token).ConfigureAwait(false);
        }
        catch (Exception redeclare)
        {
            // Never let the healing attempt take the loop down -- it is best-effort by nature, and the broker
            // being unreachable is exactly when it will fail.
            _logger.LogWarning(redeclare, "Could not re-declare the broker entity for {Uri}", _uri);
        }
    }

    /// <summary>
    /// Cancel the loop and await its completion, up to <paramref name="timeout"/>. Safe to call from background
    /// threads / shutdown; swallows the expected cancellation.
    /// </summary>
    public async Task StopAsync(TimeSpan timeout)
    {
        if (!_cancellation.IsCancellationRequested)
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
        }

        if (_task == null)
        {
            return;
        }

        try
        {
            await _task.WaitAsync(timeout).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
            _logger.LogDebug("Receive loop for {Uri} did not drain within {Timeout} during shutdown", _uri, timeout);
        }
        catch (OperationCanceledException)
        {
            // expected
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cancellation.IsCancellationRequested)
        {
            await _cancellation.CancelAsync().ConfigureAwait(false);
        }

        if (_task != null)
        {
            try
            {
                // We own _task (created in Start) — awaiting it here is safe.
#pragma warning disable VSTHRD003
                await _task.ConfigureAwait(false);
#pragma warning restore VSTHRD003
            }
            catch (OperationCanceledException)
            {
                // expected on shutdown
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "Error awaiting the receive loop for {Uri} during disposal", _uri);
            }
        }

        _wakeSignal.Dispose();
        _cancellation.Dispose();
    }
}
