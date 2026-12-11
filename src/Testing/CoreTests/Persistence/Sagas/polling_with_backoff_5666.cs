using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Sagas;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Persistence.Sagas;

// GH-5666. The two "poll until it's done" shapes of the saga patterns docs: a saga that schedules its own next poll
// with a growing delay under an overall deadline, and a plain handler whose error policy is the polling interval
// (Temporal's "infrequent polling"). Time passes with PlayScheduledMessagesAsync(advanceBy:)
public class polling_with_backoff_5666 : IAsyncLifetime
{
    private IHost _host = null!;
    private SlowReportService _reports = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<ReportWatch>()
                    .IncludeType(typeof(FetchReportHandler))
                    .IncludeType(typeof(ReportOutcomeHandler));

                opts.Services.AddSingleton<SlowReportService>();
                opts.Services.AddSingleton<IReportService>(s => s.GetRequiredService<SlowReportService>());
            }).StartAsync();

        _reports = _host.Services.GetRequiredService<SlowReportService>();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private ReportWatch? loadWatch(Guid id)
        => _host.Services.GetRequiredService<InMemorySagaPersistor>().Load<ReportWatch>(id);

    #region sample_testing_a_polling_saga_by_letting_time_pass
    [Fact]
    public async Task the_saga_backs_off_between_polls_until_the_report_is_ready()
    {
        var id = Guid.NewGuid();
        _reports.NotReadyFor["r-1"] = 3;

        var session = await _host.InvokeMessageAndWaitAsync(new WatchReport(id, "r-1"));
        session.Scheduled.SingleMessage<PollReport>().Delay.ShouldBe(ReportWatch.FirstWait);

        // Polls at +1, +3 and +7 minutes say "not yet"; the fourth, at +15, finds the report
        session = await session.PlayScheduledMessagesAsync(advanceBy: 10.Minutes());
        session.Executed.MessagesOf<PollReport>().Count().ShouldBe(3);
        loadWatch(id)!.Wait.ShouldBe(8.Minutes());

        session = await session.PlayScheduledMessagesAsync(advanceBy: 10.Minutes());
        session.Executed.SingleMessage<ReportReady>().ReportId.ShouldBe("r-1");
        loadWatch(id).ShouldBeNull();

        // The deadline still fires later, and is dropped quietly because the saga is gone
        session = await session.PlayScheduledMessagesAsync(advanceBy: 2.Hours());
        session.Executed.MessagesOf<ReportAbandoned>().ShouldBeEmpty();
    }

    #endregion

    [Fact]
    public async Task the_deadline_ends_a_watch_that_never_finishes()
    {
        var id = Guid.NewGuid();
        _reports.NotReadyFor["r-2"] = int.MaxValue;

        var session = await _host.InvokeMessageAndWaitAsync(new WatchReport(id, "r-2"));
        session = await session.PlayScheduledMessagesAsync(advanceBy: 3.Hours());

        var abandoned = session.Executed.SingleMessage<ReportAbandoned>();
        abandoned.ReportId.ShouldBe("r-2");
        abandoned.Polls.ShouldBeGreaterThan(5);
        loadWatch(id).ShouldBeNull();

        // A poll that was already scheduled when the deadline hit finds no saga, and is dropped quietly
        session.Executed.MessagesOf<ReportReady>().ShouldBeEmpty();
    }

    // The ScheduleRetry shape below has no test of its own here. Since GH-6347 a tracked session sees a scheduled retry
    // as a scheduled message, so PlayScheduledMessagesAsync() can drive it (a_scheduled_retry_settles_a_tracked_session_6347)
}

#region sample_polling_saga_with_backoff

public record WatchReport(Guid ReportWatchId, string ReportId);

// The wait between polls grows, so the delay is on the message rather than its type
public record PollReport(Guid ReportWatchId, TimeSpan Delay) : TimeoutMessage(Delay);

// The overall deadline
public record ReportWatchExpired(Guid ReportWatchId) : TimeoutMessage(2.Hours());

public record ReportReady(Guid ReportWatchId, string ReportId, Uri Download);
public record ReportAbandoned(Guid ReportWatchId, string ReportId, int Polls);

public class ReportWatch : Saga
{
    public static readonly TimeSpan FirstWait = 1.Minutes();
    public static readonly TimeSpan LongestWait = 15.Minutes();

    public Guid Id { get; set; }
    public string ReportId { get; set; } = "";
    public int Polls { get; set; }
    public TimeSpan Wait { get; set; }

    public static (ReportWatch, PollReport, ReportWatchExpired) Start(WatchReport command)
        => (new ReportWatch { Id = command.ReportWatchId, ReportId = command.ReportId, Wait = FirstWait },
            new PollReport(command.ReportWatchId, FirstWait),
            new ReportWatchExpired(command.ReportWatchId));

    // The body of the loop. If the call throws, the usual retries apply to this one poll
    public async Task<object> Handle(PollReport _, IReportService reports, CancellationToken cancellation)
    {
        Polls++;

        var download = await reports.TryGetDownloadAsync(ReportId, cancellation);
        if (download != null)
        {
            MarkCompleted();
            return new ReportReady(Id, ReportId, download);
        }

        // Back off, up to a ceiling, and go round again
        Wait = TimeSpan.FromTicks(Math.Min(Wait.Ticks * 2, LongestWait.Ticks));
        return new PollReport(Id, Wait);
    }

    public ReportAbandoned Handle(ReportWatchExpired _)
    {
        MarkCompleted();
        return new ReportAbandoned(Id, ReportId, Polls);
    }
}

#endregion

#region sample_polling_with_scheduled_retries

public record FetchReport(string ReportId);
public record ReportFetched(string ReportId, Uri Download);

public class ReportNotReadyException(string reportId) : Exception($"Report {reportId} isn't ready yet");

// No saga at all: "not ready yet" is an exception, and the error policy is the polling interval
public static class FetchReportHandler
{
    public static void Configure(HandlerChain chain)
    {
        // Try again in 1, 2, 4, 8 and then 15 minutes. After that, the message is dead lettered
        chain.OnException<ReportNotReadyException>()
            .ScheduleRetry(1.Minutes(), 2.Minutes(), 4.Minutes(), 8.Minutes(), 15.Minutes());
    }

    public static async Task<ReportFetched> Handle(FetchReport command, IReportService reports,
        CancellationToken cancellation)
    {
        var download = await reports.TryGetDownloadAsync(command.ReportId, cancellation);
        return download == null
            ? throw new ReportNotReadyException(command.ReportId)
            : new ReportFetched(command.ReportId, download);
    }
}

#endregion

public interface IReportService
{
    Task<Uri?> TryGetDownloadAsync(string reportId, CancellationToken cancellation);
}

public class SlowReportService : IReportService
{
    // How many more times each report answers "not yet"
    public ConcurrentDictionary<string, int> NotReadyFor { get; } = new();

    public Task<Uri?> TryGetDownloadAsync(string reportId, CancellationToken cancellation)
    {
        var remaining = NotReadyFor.AddOrUpdate(reportId, -1, (_, count) => count == int.MaxValue ? count : count - 1);
        return Task.FromResult(remaining < 0 ? new Uri($"https://reports.example.com/{reportId}.csv") : null);
    }
}

public static class ReportOutcomeHandler
{
    public static void Handle(ReportReady ready) { }
    public static void Handle(ReportAbandoned abandoned) { }
    public static void Handle(ReportFetched fetched) { }
}
