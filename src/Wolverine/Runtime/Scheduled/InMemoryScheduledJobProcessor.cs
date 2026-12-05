using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Wolverine.Runtime.WorkerQueues;

namespace Wolverine.Runtime.Scheduled;

public class InMemoryScheduledJobProcessor : IScheduledJobProcessor
{
    private readonly ConcurrentDictionary<Guid, InMemoryScheduledJob> _outstandingJobs = new();

    private readonly ILocalQueue _queue;
    private readonly ILogger _logger;

    public InMemoryScheduledJobProcessor(ILocalQueue queue, ILogger? logger = null)
    {
        _queue = queue;
        _logger = logger ?? NullLogger.Instance;
    }

    /// <summary>
    /// GH-6174. The application's clock (<see cref="DurabilitySettings.Clock" />), for the times the application
    /// scheduled through <see cref="EnqueueOnApplicationClock" />
    /// </summary>
    internal TimeProvider Clock { get; set; } = TimeProvider.System;

    /// <summary>
    /// GH-6187. The runtime-wide index of waiting in-memory scheduled messages that cancelling and rescheduling
    /// search. Null for a processor nothing outside it needs to find, such as one holding batch retries
    /// </summary>
    internal InMemoryScheduledMessages? Index { get; set; }

    /// <summary>
    /// Schedule the envelope for <paramref name="executionTime" /> on the real clock, as a retry Wolverine scheduled
    /// itself is
    /// </summary>
    public void Enqueue(DateTimeOffset executionTime, Envelope envelope)
    {
        enqueue(executionTime, envelope, DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// GH-6174. Schedule the envelope for <paramref name="executionTime" /> as the application's clock reads it: a time
    /// the application computed from its own TimeProvider waits as long as that clock says is left. The wait itself is
    /// real time, so a test clock that is never moved never fires it, and a tracked session plays it instead
    /// </summary>
    internal void EnqueueOnApplicationClock(DateTimeOffset executionTime, Envelope envelope)
    {
        enqueue(executionTime, envelope, Clock.GetUtcNow());
    }

    private void enqueue(DateTimeOffset executionTime, Envelope envelope, DateTimeOffset now)
    {
        _logger.LogDebug("Enqueuing envelope {EnvelopeId} ({MessageType}) for in-memory scheduled execution at {ExecutionTime}", envelope.Id, envelope.MessageType, executionTime);
        var job = new InMemoryScheduledJob(this, envelope, executionTime, now);
        _outstandingJobs[envelope.Id] = job;

        // A job due at once can fire before it is stored above, and must not be left behind as outstanding
        if (!job.IsWaiting) remove(job);
    }

    public void PlayAll()
    {
        var outstanding = _outstandingJobs.Values.ToArray();
        foreach (var job in outstanding) job.Enqueue();
    }

    public void Play(DateTime executionTime)
    {
        var outstanding = _outstandingJobs.Values.ToArray();
        foreach (var job in outstanding)
        {
            if (job.ExecutionTime <= executionTime)
            {
                job.Enqueue();
            }
        }
    }

    public Task EmptyAllAsync()
    {
        var outstanding = _outstandingJobs.Values.ToArray();
        foreach (var job in outstanding) job.Cancel();

        return Task.CompletedTask;
    }

    public int Count()
    {
        return _outstandingJobs.Count;
    }

    ScheduledJob[] IScheduledJobProcessor.QueuedJobs()
    {
        var jobs = _outstandingJobs.Values.ToArray();
        var result = new ScheduledJob[jobs.Length];
        for (var i = 0; i < jobs.Length; i++)
        {
            result[i] = jobs[i].ToReport();
        }

        return result;
    }

    public void Dispose()
    {
        var outstanding = _outstandingJobs.Values.ToArray();
        foreach (var job in outstanding)
            job.Cancel();

        _outstandingJobs.Clear();
    }

    // Only this job's own entry: a job replaced under the same envelope id must not take its replacement with it
    private void remove(InMemoryScheduledJob job)
    {
        _outstandingJobs.TryRemove(new KeyValuePair<Guid, InMemoryScheduledJob>(job.Envelope.Id, job));
        Index?.Remove(job);
    }

    public class InMemoryScheduledJob : IDisposable
    {
        private const int Waiting = 0;
        private const int Fired = 1;
        private const int Cancelled = 2;

        private readonly CancellationTokenSource _cancellation;
        private readonly InMemoryScheduledJobProcessor _parent;
        private readonly Task _task;

        // GH-6187. Waiting until exactly one of firing or cancelling wins, so a cancel that reports success never
        // races a message onto its queue
        private int _state = Waiting;

        public InMemoryScheduledJob(InMemoryScheduledJobProcessor parent, Envelope envelope,
            DateTimeOffset executionTime) : this(parent, envelope, executionTime, DateTimeOffset.UtcNow)
        {
        }

        // GH-6174: now is read from the clock the execution time was computed from
        internal InMemoryScheduledJob(InMemoryScheduledJobProcessor parent, Envelope envelope,
            DateTimeOffset executionTime, DateTimeOffset now)
        {
            _parent = parent;
            ExecutionTime = executionTime.ToUniversalTime();
            envelope.ScheduledTime = null;

            Envelope = envelope;
            ReceivedAt = DateTimeOffset.UtcNow;

            // Findable before its timer can fire, so a job that fires at once still leaves the index
            _parent.Index?.Add(this);

            _cancellation = new CancellationTokenSource();
            var delayTime = ExecutionTime.Subtract(now);
            if (delayTime <= TimeSpan.Zero)
            {
                _parent._logger.LogDebug("Scheduled envelope {EnvelopeId} ({MessageType}) firing immediately (execution time already passed)", envelope.Id, envelope.MessageType);
                _task = Task.Run(() => publish());
            }
            else
            {
                _parent._logger.LogDebug("Scheduled envelope {EnvelopeId} ({MessageType}) will fire after delay of {DelayTime}", envelope.Id, envelope.MessageType, delayTime);
                _task = Task.Delay(delayTime, _cancellation.Token).ContinueWith(_ => publish(), TaskScheduler.Default);
            }
        }

        public DateTimeOffset ExecutionTime { get; }

        public DateTimeOffset ReceivedAt { get; }

        public Envelope Envelope { get; }

        internal InMemoryScheduledJobProcessor Processor => _parent;

        /// <summary>
        /// GH-6187. Is this job still waiting for its time, neither fired nor cancelled?
        /// </summary>
        internal bool IsWaiting => Volatile.Read(ref _state) == Waiting;

        public void Dispose()
        {
            _cancellation.Cancel();
            _cancellation.Dispose();
            _task.Dispose();
        }

        private void publish()
        {
            if (!_cancellation.IsCancellationRequested)
            {
                Enqueue();
            }
        }

        public void Cancel()
        {
            Interlocked.CompareExchange(ref _state, Cancelled, Waiting);
            _cancellation.Cancel();
            _parent.remove(this);
        }

        /// <summary>
        /// GH-6187. Cancel this job if it has not fired yet. False when it already fired or was cancelled, so the
        /// message is already on its way
        /// </summary>
        internal bool TryCancel()
        {
            if (Interlocked.CompareExchange(ref _state, Cancelled, Waiting) != Waiting) return false;

            _cancellation.Cancel();
            _parent.remove(this);
            return true;
        }

        public ScheduledJob ToReport()
        {
            return new ScheduledJob(Envelope.Id)
            {
                ExecutionTime = ExecutionTime,
                ReceivedAt = ReceivedAt,
                MessageType = Envelope.MessageType
            };
        }

        public void Enqueue()
        {
            // GH-6187. Fires once, and never after a cancel won
            if (Interlocked.CompareExchange(ref _state, Fired, Waiting) != Waiting) return;

            _parent._logger.LogDebug("In-memory scheduled job firing, enqueuing envelope {EnvelopeId} ({MessageType}) to local queue", Envelope.Id, Envelope.MessageType);
            _parent._queue.Enqueue(Envelope);
            _cancellation.Cancel();
            _parent.remove(this);
        }
    }
}
