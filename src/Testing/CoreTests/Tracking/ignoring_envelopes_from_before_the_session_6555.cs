using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Tracking;

/// <summary>
/// GH-6555. A message scheduled before a tracked session started -- by an earlier test, or an earlier run, whose timer
/// the durability agent recovers from the inbox -- comes due while the session is open. With
/// <c>IgnoreEnvelopesFromBeforeTheSession()</c> the session neither waits on it nor reports it, nor what its handler
/// cascades into, as its own work.
/// </summary>
public class ignoring_envelopes_from_before_the_session_6555 : IAsyncLifetime
{
    private IHost _host = null!;
    private readonly LeftoverSignals6555 _signals = new();

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(LeftoverHandlers6555));
                opts.Services.AddSingleton(_signals);
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    // The session's own act: wait until the leftover timer has fired inside the session's window
    private async Task<ITrackedSession> trackWhileTheLeftoverFiresAsync(bool ignoreFromBefore)
    {
        // Scheduled before the session, as an earlier test's timer was
        await _host.MessageBus().ScheduleAsync(new LeftoverTimer6555(), 250.Milliseconds());

        var tracking = _host.TrackActivity().Timeout(15.Seconds());
        if (ignoreFromBefore) tracking = tracking.IgnoreEnvelopesFromBeforeTheSession();

        Func<IMessageContext, Task> act = async c =>
        {
            await _signals.TimerFired.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);
            await c.SendAsync(new OwnMessage6555());
        };

        return await tracking.ExecuteAndWaitAsync(act);
    }

    [Fact]
    public async Task an_envelope_sent_before_the_session_and_its_cascade_are_ignored()
    {
        var session = await trackWhileTheLeftoverFiresAsync(ignoreFromBefore: true);

        // The leftover's cascade did run, so the session had it to ignore
        await _signals.CascadeHandled.Task.WaitAsync(10.Seconds(), TestContext.Current.CancellationToken);

        var types = session.AllRecordsInOrder().Select(x => x.Message?.GetType()).ToArray();
        types.ShouldNotContain(typeof(LeftoverTimer6555));
        types.ShouldNotContain(typeof(LeftoverCascade6555));

        // The session's own work is tracked as ever
        types.ShouldContain(typeof(OwnMessage6555));
    }

    [Fact]
    public async Task without_the_option_the_session_reports_the_leftover_as_its_own()
    {
        var session = await trackWhileTheLeftoverFiresAsync(ignoreFromBefore: false);

        session.AllRecordsInOrder().Select(x => x.Message?.GetType()).ShouldContain(typeof(LeftoverTimer6555));
    }
}

public record LeftoverTimer6555;

public record LeftoverCascade6555;

public record OwnMessage6555;

public class LeftoverSignals6555
{
    public TaskCompletionSource TimerFired { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource CascadeHandled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
}

public static class LeftoverHandlers6555
{
    public static LeftoverCascade6555 Handle(LeftoverTimer6555 message, LeftoverSignals6555 signals)
    {
        signals.TimerFired.TrySetResult();
        return new LeftoverCascade6555();
    }

    public static void Handle(LeftoverCascade6555 message, LeftoverSignals6555 signals) => signals.CascadeHandled.TrySetResult();

    public static void Handle(OwnMessage6555 message)
    {
    }
}
