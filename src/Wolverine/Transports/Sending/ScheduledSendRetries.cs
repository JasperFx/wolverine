using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Wolverine.Logging;
using Wolverine.Persistence.Durability;

namespace Wolverine.Transports.Sending;

/// <summary>
///     A sending agent that can send a message again at a later time
/// </summary>
internal interface IRetriesSendsLater
{
    void RetryAt(Envelope envelope, DateTimeOffset time);
}

/// <summary>
///     GH-7145. The messages of one sending agent that a <c>ScheduleRetry(...)</c> sending failure rule put off, kept in
///     memory until their time. A durable message keeps its outbox row all the while, so a node that stops or crashes
///     loses nothing
/// </summary>
internal class ScheduledSendRetries
{
    // Keyed by the retry and not by the envelope, in the order they were put off. Whoever takes a retry out of here sends
    // its message, so it is never sent twice
    private readonly ConcurrentDictionary<long, Envelope> _waiting = new();
    private readonly ILogger _logger;
    private readonly IMessageOutbox? _outbox;
    private readonly Func<Envelope, Task> _send;
    private readonly DurabilitySettings _settings;
    private long _last;
    private int _handingOver;
    private volatile bool _stopped;

    public ScheduledSendRetries(DurabilitySettings settings, ILogger logger, IMessageOutbox? outbox,
        Func<Envelope, Task> send)
    {
        _settings = settings;
        _logger = logger;
        _outbox = outbox;
        _send = send;
    }

    public Envelope[] Waiting => _waiting.OrderBy(x => x.Key).Select(x => x.Value).ToArray();

    /// <summary>
    ///     Whether a message was taken out of here and its sender does not count it yet
    /// </summary>
    public bool IsHandingOver => Volatile.Read(ref _handingOver) > 0;

    public void Add(Envelope envelope, DateTimeOffset time)
    {
        var id = Hold(envelope);
        _ = sendAtAsync(id, time);
    }

    /// <summary>
    ///     Keep a message that will not be sent any more, for the warning at the end of the shutdown
    /// </summary>
    public long Hold(Envelope envelope)
    {
        var id = Interlocked.Increment(ref _last);
        _waiting[id] = envelope;

        // Checked after it was added, so one that Stop() missed goes as well
        if (_stopped) _waiting.TryRemove(id, out _);
        return id;
    }

    /// <summary>
    ///     Send everything that waits here now, without waiting for its time or for the sends
    /// </summary>
    public void SendAllNow()
    {
        Interlocked.Increment(ref _handingOver);
        _ = Task.Run(async () =>
        {
            try
            {
                foreach (var id in _waiting.Keys.Order().ToArray()) await sendAsync(id).ConfigureAwait(false);
            }
            finally
            {
                Interlocked.Decrement(ref _handingOver);
            }
        });
    }

    /// <summary>
    ///     Forget everything that waits here, and whatever would still be added. For a durable agent, before the node
    ///     gives up its outbox rows and another one may send them
    /// </summary>
    public void Stop()
    {
        _stopped = true;
        _waiting.Clear();
    }

    private async Task sendAtAsync(long id, DateTimeOffset time)
    {
        // The time is on the application's clock, the wait is real time, as it is for every in-memory schedule
        var delay = time - _settings.Clock.GetUtcNow();
        try
        {
            // Never on the caller's thread: it can be inside the sender's own block, which has to go on
            await Task.Delay(delay > TimeSpan.Zero ? delay : TimeSpan.FromMilliseconds(1), _settings.Cancellation)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // The application stopped, and has already logged what was still waiting here
            return;
        }

        await sendAsync(id).ConfigureAwait(false);
    }

    private async Task sendAsync(long id)
    {
        Interlocked.Increment(ref _handingOver);
        Task sending;
        try
        {
            if (!_waiting.TryRemove(id, out var envelope)) return;
            sending = sendOrDiscardAsync(envelope);
        }
        finally
        {
            Interlocked.Decrement(ref _handingOver);
        }

        await sending.ConfigureAwait(false);
    }

    private async Task sendOrDiscardAsync(Envelope envelope)
    {
        try
        {
            if (envelope.IsExpired())
            {
                _logger.DiscardedExpired([envelope]);
                if (_outbox != null) await _outbox.DeleteOutgoingAsync(envelope).ConfigureAwait(false);
                return;
            }

            await _send(envelope).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            _logger.LogError(e, "Error sending message {EnvelopeId} to {Destination} again at its scheduled time",
                envelope.Id, envelope.Destination);
        }
    }
}
