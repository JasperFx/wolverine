using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.ErrorHandling;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Tracking;

// GH-6347. A handler that fails with an exception a ScheduleRetry() policy covers reschedules its message. A tracked
// session sees that as the message being scheduled: the session settles, Scheduled shows the retry, and
// PlayScheduledMessagesAsync(advanceBy:) plays it through the queue with the retries it has left. So "retry until done"
// polling, where the error policy is the polling interval, can be driven to completion in a test
public class a_scheduled_retry_settles_a_tracked_session_6347 : IAsyncLifetime
{
    private IHost _host = null!;
    private ExportArchive _archive = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(FetchExportHandler))
                    .IncludeType(typeof(ExportFetchedHandler));
                opts.Services.AddSingleton<ExportArchive>();
            }).StartAsync();

        _archive = _host.Services.GetRequiredService<ExportArchive>();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<ITrackedSession> fetchAsync(string exportId)
        => _host.TrackActivity().DoNotAssertOnExceptionsDetected().SendMessageAndWaitAsync(new FetchExport(exportId));

    [Fact]
    public async Task the_reschedule_settles_the_session_as_a_scheduled_message()
    {
        _archive.NotReadyFor["e-1"] = 2;

        var session = await fetchAsync("e-1");

        session.Status.ShouldBe(TrackingStatus.Completed);
        session.Scheduled.SingleMessage<FetchExport>().ExportId.ShouldBe("e-1");
        session.Executed.MessagesOf<ExportFetched>().ShouldBeEmpty();
        _archive.Attempts["e-1"].ShouldBe(1);
    }

    [Fact]
    public async Task playing_the_scheduled_retries_drives_the_polling_to_completion()
    {
        #region sample_playing_scheduled_retries
        // Not ready for the first two attempts
        _archive.NotReadyFor["e-2"] = 2;

        // The first attempt fails, and the error policy schedules a retry a minute out. The session sees the message
        // as scheduled, and completes
        var session = await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new FetchExport("e-2"));

        // Plays the retry due at +1 minute, which fails again, then the one it scheduled at +3 minutes
        session = await session.PlayScheduledMessagesAsync(advanceBy: 10.Minutes());

        session.Executed.SingleMessage<ExportFetched>().ExportId.ShouldBe("e-2");
        #endregion

        _archive.Attempts["e-2"].ShouldBe(3);
    }

    [Fact]
    public async Task each_retry_waits_out_its_own_delay()
    {
        _archive.NotReadyFor["e-3"] = 2;

        var session = await fetchAsync("e-3");

        // The first retry is due after a minute
        session = await session.PlayScheduledMessagesAsync(advanceBy: 30.Seconds());
        session.Executed.MessagesOf<FetchExport>().ShouldBeEmpty();
        _archive.Attempts["e-3"].ShouldBe(1);

        session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Minutes());
        _archive.Attempts["e-3"].ShouldBe(2);
        session.Scheduled.SingleMessage<FetchExport>().ExportId.ShouldBe("e-3");

        // The second retry is the second delay, two minutes, after the first
        session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Minutes());
        _archive.Attempts["e-3"].ShouldBe(2);

        session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Minutes());
        _archive.Attempts["e-3"].ShouldBe(3);
        session.Executed.SingleMessage<ExportFetched>().ExportId.ShouldBe("e-3");
    }

    [Fact]
    public async Task the_retries_left_run_out_as_they_would_in_production()
    {
        // Never ready: the first attempt and five scheduled retries, then the dead letter queue
        _archive.NotReadyFor["e-4"] = 100;

        var session = await fetchAsync("e-4");
        session = await session.PlayScheduledMessagesAsync(advanceBy: 1.Hours());

        _archive.Attempts["e-4"].ShouldBe(6);
        session.MovedToErrorQueue.SingleMessage<FetchExport>().ExportId.ShouldBe("e-4");
        session.Executed.MessagesOf<ExportFetched>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_message_that_succeeds_first_time_is_tracked_as_before()
    {
        var session = await fetchAsync("e-5");

        session.Executed.SingleMessage<ExportFetched>().ExportId.ShouldBe("e-5");
        session.Scheduled.MessagesOf<FetchExport>().ShouldBeEmpty();
    }
}

public record FetchExport(string ExportId);

public record ExportFetched(string ExportId);

public class ExportNotReadyException(string exportId) : Exception($"Export {exportId} is not ready yet");

public class ExportArchive
{
    public Dictionary<string, int> NotReadyFor { get; } = new();
    public Dictionary<string, int> Attempts { get; } = new();
}

#region sample_retry_until_done_polling_handler
public static class FetchExportHandler
{
    // The error policy is the polling interval
    public static void Configure(HandlerChain chain)
    {
        chain.OnException<ExportNotReadyException>()
            .ScheduleRetry(1.Minutes(), 2.Minutes(), 4.Minutes(), 8.Minutes(), 15.Minutes());
    }

    public static ExportFetched Handle(FetchExport command, ExportArchive archive)
    {
        var attempts = archive.Attempts[command.ExportId] = archive.Attempts.GetValueOrDefault(command.ExportId) + 1;
        if (attempts <= archive.NotReadyFor.GetValueOrDefault(command.ExportId))
        {
            throw new ExportNotReadyException(command.ExportId);
        }

        return new ExportFetched(command.ExportId);
    }
}
#endregion

public static class ExportFetchedHandler
{
    public static void Handle(ExportFetched fetched)
    {
    }
}
