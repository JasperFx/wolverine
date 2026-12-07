using System.Diagnostics;
using System.Reflection;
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

        // GH-6243. A Debug build of Wolverine compiles every async method's state machine as a class, so each
        // await-free call still allocates one per async frame: 512 B per call on this path, every byte of it
        // <InvokeAsync>, <InvokeInlineAsync>, <flushOutgoingMessagesAsync> and <beginFlushAsync> state machines.
        // That is the compiler's Debug codegen, not Wolverine's, and says nothing about what a user's Release
        // build pays. `./build.sh CoreTests` builds Debug on a developer machine; CI and LocalGate build Release.
        Assert.SkipWhen(WolverineIsAnUnoptimizedBuild,
            "Wolverine is a Debug build: its async state machines are classes, so allocations are not measurable");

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

    /// <summary>
    /// GH-6243. The skip above must only ever fire for a Debug build: a Release build that read as unoptimized
    /// would skip the allocation check in CI forever, and a plain InvokeAsync could regress unnoticed. Wolverine and
    /// this project are always built in the same configuration, so the test's own symbols say which answer is right.
    /// </summary>
    [Fact]
    public void only_a_debug_build_of_wolverine_skips_the_allocation_check()
    {
#if DEBUG
        WolverineIsAnUnoptimizedBuild.ShouldBeTrue();
#else
        WolverineIsAnUnoptimizedBuild.ShouldBeFalse();
#endif
    }

    internal static bool WolverineIsAnUnoptimizedBuild
        => typeof(IMessageBus).Assembly.GetCustomAttribute<DebuggableAttribute>()?.IsJITOptimizerDisabled == true;
}

public record AllocationProbe;

public class AllocationProbeHandler
{
    public static void Handle(AllocationProbe message)
    {
        // Nothing: the cost being measured is Wolverine's
    }
}
