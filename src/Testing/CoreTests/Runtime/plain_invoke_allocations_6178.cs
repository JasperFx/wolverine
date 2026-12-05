using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Shouldly;
using Wolverine;
using Wolverine.Runtime;
using Xunit;

namespace CoreTests.Runtime;

/// <summary>
/// GH-6178. GH-5962 put a step into both success paths of the executor that stores a handler's durable
/// outgoing messages before it completes. With the option off (the default) that step must not cost a plain
/// InvokeAsync anything: it once allocated its state's closure before checking the option, 24 B per call on
/// the hottest path in Wolverine.
/// </summary>
public class plain_invoke_allocations_6178 : IAsyncLifetime
{
    private const int WarmUpCalls = 5_000;
    private const int MeasuredCalls = 20_000;

    private readonly ITestOutputHelper _output;
    private IHost _host = null!;

    public plain_invoke_allocations_6178(ITestOutputHelper output)
    {
        _output = output;
    }

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .ConfigureLogging(x => x.ClearProviders())
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<AllocationProbeHandler>();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_plain_invoke_does_not_pay_for_persisting_outgoing_messages_before_completion()
    {
        // A listener anywhere in the process (another test's tracing, say) starts an Activity per call,
        // which would swamp the bytes this measures
        Assert.SkipWhen(WolverineTracing.ActivitySource.HasListeners(), "an ActivityListener is attached to Wolverine's source");

        var bus = _host.MessageBus();
        var message = new AllocationProbe();

        for (var i = 0; i < WarmUpCalls; i++)
        {
            await bus.InvokeAsync(message, CancellationToken.None);
        }

        // The handler completes synchronously, so every call runs on this thread
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < MeasuredCalls; i++)
        {
            await bus.InvokeAsync(message, CancellationToken.None);
        }

        var bytesPerCall = (GC.GetAllocatedBytesForCurrentThread() - before) / (double)MeasuredCalls;
        _output.WriteLine($"Plain InvokeAsync: {bytesPerCall:F2} B per call");

        // 24 B per call is a whole object; anything below 12 B on average is noise from the runtime
        bytesPerCall.ShouldBeLessThan(12);
    }
}

public record AllocationProbe;

public class AllocationProbeHandler
{
    public static void Handle(AllocationProbe message)
    {
        // Nothing: the cost being measured is Wolverine's
    }
}
