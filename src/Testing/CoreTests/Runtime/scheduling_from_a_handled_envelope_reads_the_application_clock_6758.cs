using System.Diagnostics;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Time.Testing;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Xunit;

namespace CoreTests.Runtime;

/// <summary>
/// GH-6758. Since GH-6174 and GH-6181 the scheduled message pollers, ScheduleRetry() and DeliveryOptions.ScheduleDelay
/// read the application's clock, but a delay scheduled on the envelope being handled, the documented way for a custom
/// error action to reschedule a message (Envelope.ScheduleDelayed(), Envelope.ScheduleDelay), still counted from the real
/// clock, and so did the "now" an inline continuation is handed. These are the in-process halves; the durable poller
/// running such a rescheduled message is covered in PostgresqlTests.
/// </summary>
public class scheduling_from_a_handled_envelope_reads_the_application_clock_6758 : IAsyncLifetime
{
    // A date in the real past, as a test's frozen clock often is
    private static readonly DateTimeOffset Start = new(2025, 1, 15, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeTimeProvider _clock = new(Start);
    private IHost? _host;

    public ValueTask InitializeAsync()
    {
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        if (_host != null)
        {
            await _host.StopAsync();
            _host.Dispose();
        }
    }

    private async Task<IHost> startAsync(Action<WolverineOptions> configure)
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6758Handler));
                opts.PublishMessage<Gh6758Message>().ToLocalQueue("gh6758");
                opts.Services.AddSingleton<TimeProvider>(_clock);

                configure(opts);
            }).StartAsync();

        return _host;
    }

    private async Task<DateTimeOffset?> scheduledTimeComputedInACustomActionAsync(
        Func<Envelope, DateTimeOffset?> schedule)
    {
        var computed = new TaskCompletionSource<DateTimeOffset?>(TaskCreationOptions.RunContinuationsAsynchronously);

        var host = await startAsync(opts =>
        {
            opts.OnException<Gh6758Failure>().CustomActionIndefinitely(async (_, lifecycle, _) =>
            {
                computed.TrySetResult(schedule(lifecycle.Envelope!));
                await lifecycle.CompleteAsync();
            }, "Compute a scheduled time from the failed envelope");
        });

        await host.MessageBus().PublishAsync(new Gh6758Message(Guid.NewGuid()));

        return await computed.Task.WaitAsync(15.Seconds(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task schedule_delayed_counts_from_the_application_clock()
    {
        var scheduledTime = await scheduledTimeComputedInACustomActionAsync(e => e.ScheduleDelayed(1.Seconds()).ScheduledTime);

        // It was the real clock plus a second, so a poller reading the application's clock never found it due
        scheduledTime.ShouldBe(Start.AddSeconds(1));
    }

    [Fact]
    public async Task schedule_delay_counts_from_the_application_clock()
    {
        var scheduledTime = await scheduledTimeComputedInACustomActionAsync(e =>
        {
            e.ScheduleDelay = 1.Seconds();
            return e.ScheduledTime;
        });

        scheduledTime.ShouldBe(Start.AddSeconds(1));
    }

    [Theory]
    [InlineData(InvokeTracingMode.Lightweight)]
    [InlineData(InvokeTracingMode.Full)]
    public async Task an_inline_continuation_is_handed_the_application_clock(InvokeTracingMode tracing)
    {
        var continuation = new RecordsNowInline();

        var host = await startAsync(opts =>
        {
            opts.InvokeTracing = tracing;
            opts.OnException<Gh6758Failure>().ContinueWith(continuation);
        });

        await host.MessageBus().InvokeAsync(new Gh6758Message(Guid.NewGuid()), TestContext.Current.CancellationToken);

        // The handler pipeline hands a queued message's continuation the application's clock, and an inline
        // retry was handed the real one
        continuation.Now.ShouldBe(Start);
    }
}

public record Gh6758Message(Guid Id);

public class Gh6758Failure() : Exception("Failing so an error action runs");

public static class Gh6758Handler
{
    public static void Handle(Gh6758Message message)
    {
        throw new Gh6758Failure();
    }
}

public class RecordsNowInline : IContinuationSource, IContinuation, IInlineContinuation
{
    public DateTimeOffset? Now { get; private set; }

    public string Description => "Record the time an inline continuation is handed";

    public IContinuation Build(Exception ex, Envelope envelope)
    {
        return this;
    }

    public ValueTask ExecuteAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime, DateTimeOffset now,
        Activity? activity)
    {
        return ValueTask.CompletedTask;
    }

    public ValueTask<InvokeResult> ExecuteInlineAsync(IEnvelopeLifecycle lifecycle, IWolverineRuntime runtime,
        DateTimeOffset now, Activity? activity, CancellationToken cancellation)
    {
        Now = now;
        return ValueTask.FromResult(InvokeResult.Stop);
    }
}
