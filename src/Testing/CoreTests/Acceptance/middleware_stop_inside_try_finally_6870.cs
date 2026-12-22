using System.Diagnostics.CodeAnalysis;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Frames;
using JasperFx.CodeGeneration.Model;
using JasperFx.Core.Reflection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Middleware;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Acceptance;

/// <summary>
/// GH-6870. #6865 orders a middleware stop ahead of anything that reads what the middleware returned alongside
/// it. Two gaps: a Before with Finally methods is wrapped in a try/finally, so the call and its stop are not in
/// the chain's frame list and the ordering never saw them; and the stop check for a Before without Finally was
/// emitted twice.
/// </summary>
public class middleware_stop_inside_try_finally_6870
{
    [Fact]
    public async Task a_middleware_stop_check_is_emitted_once()
    {
        using var host = await startAsync<StopOnce6870Middleware>(typeof(StopOnce6870Handler), pullAReadForward: false);

        var source = sourceCode(host, typeof(StopOnce6870Command));

        countStops(source).ShouldBe(1, source);

        var stop = source.IndexOf("HandlerContinuation.Stop", StringComparison.Ordinal);
        var handle = source.IndexOf(".Handle(", StringComparison.Ordinal);
        stop.ShouldBeGreaterThan(-1);
        handle.ShouldBeGreaterThan(stop, source);
    }

    [Fact]
    public async Task a_stop_inside_try_finally_is_checked_before_a_frame_placed_ahead_of_the_middleware()
    {
        using var host = await startAsync<StopWithFinally6870Middleware>(typeof(StopWithFinally6870Handler),
            pullAReadForward: true);

        var source = sourceCode(host, typeof(StopWithFinally6870Command));

        // The read was inserted at the front of the chain, the way a batched query lands ahead of the middleware.
        // It has to end up after the stop, and the stop has to be emitted once, inside the try, before finally.
        countStops(source).ShouldBe(1, source);

        var stop = source.IndexOf("HandlerContinuation.Stop", StringComparison.Ordinal);
        var touch = source.IndexOf(".Touch(", StringComparison.Ordinal);
        var final = source.IndexOf(".Finally(", StringComparison.Ordinal);
        stop.ShouldBeGreaterThan(-1, source);
        touch.ShouldBeGreaterThan(stop, source);
        final.ShouldBeGreaterThan(touch, source);

        var touched = StopWithFinally6870Middleware.Touched;
        var handled = StopWithFinally6870Handler.Handled;
        var finals = StopWithFinally6870Middleware.FinallyCalls;

        // Stop path: the read must not run on the null the middleware returned, and Finally still runs.
        await host.InvokeMessageAndWaitAsync(new StopWithFinally6870Command("missing", Stop: true));

        (StopWithFinally6870Middleware.Touched - touched).ShouldBe(0);
        StopWithFinally6870Handler.Handled.ShouldBe(handled);
        (StopWithFinally6870Middleware.FinallyCalls - finals).ShouldBe(1);

        await host.InvokeMessageAndWaitAsync(new StopWithFinally6870Command("found", Stop: false));

        (StopWithFinally6870Middleware.Touched - touched).ShouldBe(1);
        StopWithFinally6870Handler.Handled.ShouldBe(handled + 1);
        (StopWithFinally6870Middleware.FinallyCalls - finals).ShouldBe(2);
    }

    private static int countStops(string source)
        => source.Split("HandlerContinuation.Stop").Length - 1;

    private static string sourceCode(IHost host, Type messageType)
    {
        var runtime = host.GetRuntime();
        runtime.Handlers.HandlerFor(messageType);
        return runtime.Handlers.ChainFor(messageType).ShouldNotBeNull().SourceCode.ShouldNotBeNull();
    }

    private static Task<IHost> startAsync<[DynamicallyAccessedMembers(MiddlewarePolicy.MiddlewareMembers)] T>(
        Type handler, bool pullAReadForward)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.MediatorOnly;
                opts.ApplicationAssembly = typeof(middleware_stop_inside_try_finally_6870).Assembly;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(handler);
                opts.Policies.AddMiddleware<T>(chain => chain.MessageType == handler.GetMethod("Handle")!.GetParameters()[0].ParameterType);

                if (pullAReadForward)
                {
                    opts.CodeGeneration.MethodPreCompilation.Add(new PlaceReadAheadOfMiddleware6870());
                }
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    /// <summary>
    /// Stands in for the batched query #6865 describes: a frame inserted ahead of the middleware that reads the
    /// value the middleware returned alongside its stop.
    /// </summary>
    private sealed class PlaceReadAheadOfMiddleware6870 : IMethodPreCompilationPolicy
    {
        public void Apply(IGeneratedMethod method)
        {
            var publishesTheGate = false;
            foreach (var frame in method.Frames)
            {
                foreach (var created in frame.Creates)
                {
                    if (created.VariableType == typeof(Gate6870)) publishesTheGate = true;
                }
            }

            if (publishesTheGate)
            {
                method.Frames.Insert(0, new ReadGateFrame6870());
            }
        }
    }

    private sealed class ReadGateFrame6870 : SyncFrame
    {
        private Variable? _gate;

        public override IEnumerable<Variable> FindVariables(IMethodVariables chain)
        {
            _gate = chain.FindVariable(typeof(Gate6870));
            yield return _gate;
        }

        public override void GenerateCode(GeneratedMethod method, ISourceWriter writer)
        {
            writer.Write(
                $"{typeof(StopWithFinally6870Middleware).FullNameInCode()}.{nameof(StopWithFinally6870Middleware.Touch)}({_gate!.Usage});");
            Next?.GenerateCode(method, writer);
        }
    }
}

public sealed class Gate6870;

public record StopOnce6870Command(string Name, bool Stop);

public record StopWithFinally6870Command(string Name, bool Stop);

[WolverineIgnore]
public class StopOnce6870Middleware
{
    public static (HandlerContinuation, Gate6870?) Validate(StopOnce6870Command command)
        => command.Stop
            ? (HandlerContinuation.Stop, null)
            : (HandlerContinuation.Continue, new Gate6870());
}

[WolverineIgnore]
public static class StopOnce6870Handler
{
    public static void Handle(StopOnce6870Command command, Gate6870 gate)
    {
    }
}

[WolverineIgnore]
public class StopWithFinally6870Middleware
{
    public static int Touched;
    public static int FinallyCalls;

    public static (HandlerContinuation, Gate6870?) Validate(StopWithFinally6870Command command)
        => command.Stop
            ? (HandlerContinuation.Stop, null)
            : (HandlerContinuation.Continue, new Gate6870());

    public static void Touch(Gate6870? gate)
    {
        if (gate is null) throw new NullReferenceException("Read the middleware result before its stop check");

        Interlocked.Increment(ref Touched);
    }

    public static void Finally() => Interlocked.Increment(ref FinallyCalls);
}

[WolverineIgnore]
public static class StopWithFinally6870Handler
{
    public static int Handled;

    public static void Handle(StopWithFinally6870Command command, Gate6870 gate)
    {
        if (gate is null) throw new NullReferenceException("Handler ran on the stop path");

        Interlocked.Increment(ref Handled);
    }
}
