using System.Collections.Concurrent;
using Wolverine.Persistence.Durability.ScheduledMessageManagement;
using static Wolverine.Runtime.Scheduled.InMemoryScheduledJobProcessor;

namespace Wolverine.Runtime.Scheduled;

/// <summary>
/// GH-6187. Every message waiting in one of this application's in-memory schedulers: the buffered local queues'
/// and the one behind scheduled sends when there is no message store. Cancelling and rescheduling search here, and
/// so does <see cref="IScheduledMessages"/> when the application has no message store at all.
/// </summary>
/// <remarks>
/// A job is in here from the moment it is scheduled until it fires or is cancelled. Firing and cancelling race
/// on the job's own state, so a cancel this reports never lets the message run, and a message that already
/// fired is counted as too late
/// </remarks>
internal class InMemoryScheduledMessages : IScheduledMessages
{
    private readonly ConcurrentDictionary<InMemoryScheduledJob, byte> _jobs = new();

    public InMemoryScheduledMessages(Uri uri)
    {
        Uri = uri;
    }

    public Uri Uri { get; }

    public int Count => _jobs.Count;

    internal void Add(InMemoryScheduledJob job) => _jobs[job] = 0;

    internal void Remove(InMemoryScheduledJob job) => _jobs.TryRemove(job, out _);

    private IEnumerable<(InMemoryScheduledJob Job, ScheduledMessageFacts Facts)> matching(ScheduledMessageQuery query)
    {
        foreach (var job in _jobs.Keys)
        {
            var facts = ScheduledMessageFacts.For(job.Envelope, job.ExecutionTime);
            if (facts.Matches(query)) yield return (job, facts);
        }
    }

    public ScheduledMessageChangeResult TryCancel(ScheduledMessageQuery query)
    {
        var cancelled = 0;
        var tooLate = 0;

        foreach (var (job, _) in matching(query).ToArray())
        {
            if (job.TryCancel())
            {
                cancelled++;
            }
            else
            {
                tooLate++;
            }
        }

        return new ScheduledMessageChangeResult { Cancelled = cancelled, TooLate = tooLate };
    }

    public ScheduledMessageChangeResult TryReschedule(ScheduledMessageQuery query, DateTimeOffset newExecutionTime)
    {
        var rescheduled = 0;
        var tooLate = 0;

        foreach (var (job, _) in matching(query).ToArray())
        {
            // Take it off its timer first: only a job that had not fired yet moves, and it moves on the same
            // in-memory scheduler, onto the application's clock like any time the application scheduled
            if (job.TryCancel())
            {
                job.Processor.EnqueueOnApplicationClock(newExecutionTime, job.Envelope);
                rescheduled++;
            }
            else
            {
                tooLate++;
            }
        }

        return new ScheduledMessageChangeResult { Rescheduled = rescheduled, TooLate = tooLate };
    }

    public Task<ScheduledMessageResults> QueryAsync(ScheduledMessageQuery query, CancellationToken token)
    {
        var all = matching(query)
            .Where(x => x.Job.IsWaiting)
            .OrderBy(x => x.Job.ExecutionTime)
            .Select(x => x.Facts.ToSummary(x.Job.ReceivedAt, x.Job.Envelope.Attempts))
            .ToList();

        if (query.PageNumber <= 0) query.PageNumber = 1;

        var messages = query.PageSize > 0
            ? all.Skip((query.PageNumber - 1) * query.PageSize).Take(query.PageSize).ToList()
            : all;

        return Task.FromResult(new ScheduledMessageResults
        {
            PageNumber = query.PageNumber,
            TotalCount = all.Count,
            DatabaseUri = Uri,
            Messages = messages
        });
    }

    public Task CancelAsync(ScheduledMessageQuery query, CancellationToken token)
    {
        TryCancel(query);
        return Task.CompletedTask;
    }

    public Task RescheduleAsync(Guid envelopeId, DateTimeOffset newExecutionTime, CancellationToken token)
    {
        TryReschedule(new ScheduledMessageQuery { MessageIds = [envelopeId] }, newExecutionTime);
        return Task.CompletedTask;
    }

    public Task RescheduleAsync(ScheduledMessageQuery query, DateTimeOffset newExecutionTime, CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);
        TryReschedule(query, newExecutionTime);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<ScheduledMessageCount>> SummarizeAsync(string serviceName, CancellationToken token)
    {
        IReadOnlyList<ScheduledMessageCount> counts = _jobs.Keys
            .Where(x => x.IsWaiting)
            .Select(x => ScheduledMessageFacts.For(x.Envelope, x.ExecutionTime).MessageType ?? "unknown")
            .GroupBy(x => x)
            .Select(x => new ScheduledMessageCount(serviceName, x.Key, Uri, x.Count()))
            .ToList();

        return Task.FromResult(counts);
    }

    // The in-memory schedulers fire on their own timers, so a job still here and waiting has not run: "now" decides
    // nothing that the job's own state does not decide exactly
    public Task<ScheduledMessageChangeResult> TryCancelAsync(ScheduledMessageQuery query, DateTimeOffset now,
        CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);
        return Task.FromResult(TryCancel(query));
    }

    public Task<ScheduledMessageChangeResult> TryRescheduleAsync(ScheduledMessageQuery query,
        DateTimeOffset newExecutionTime, DateTimeOffset now, CancellationToken token)
    {
        ScheduledMessageSagaFilter.AssertHasCriteria(query);
        return Task.FromResult(TryReschedule(query, newExecutionTime));
    }
}
