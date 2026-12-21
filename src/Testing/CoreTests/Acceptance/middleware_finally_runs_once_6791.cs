using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Middleware;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Acceptance;

// GH-6791. A middleware class that contributes two before methods to one chain (Before and Load here) had its Finally
// methods woven once per before method, so they ran twice per message
public class middleware_finally_runs_once_6791
{
    [Fact]
    public async Task finally_runs_once_when_the_middleware_has_two_before_methods()
    {
        using var host = await startAsync<TwoBeforesGh6791Middleware>();

        var calls = TwoBeforesGh6791Middleware.Calls;
        var finals = TwoBeforesGh6791Middleware.FinallyCalls;

        await host.InvokeMessageAndWaitAsync(new Gh6791Message("one"));

        (TwoBeforesGh6791Middleware.Calls - calls).ShouldBe(2); // Before and Load, once each
        (TwoBeforesGh6791Middleware.FinallyCalls - finals).ShouldBe(1);

        var source = host.GetRuntime().Handlers.ChainFor<Gh6791Message>()!.SourceCode!;
        Regex.Matches(source, @"\.Finally\(").Count.ShouldBe(1, source);
    }

    [Fact]
    public async Task finally_still_runs_when_the_second_before_method_throws()
    {
        using var host = await startAsync<TwoBeforesGh6791Middleware>();

        var finals = TwoBeforesGh6791Middleware.FinallyCalls;

        await Should.ThrowAsync<DivideByZeroException>(() =>
            host.MessageBus().InvokeAsync(new Gh6791Message("throw-in-load")));

        (TwoBeforesGh6791Middleware.FinallyCalls - finals).ShouldBe(1);
    }

    [Fact]
    public async Task finally_runs_once_with_a_sync_and_an_async_before_method()
    {
        using var host = await startAsync<SyncAndAsyncBeforesGh6791Middleware>();

        var finals = SyncAndAsyncBeforesGh6791Middleware.FinallyCalls;

        await host.InvokeMessageAndWaitAsync(new Gh6791Message("two"));

        (SyncAndAsyncBeforesGh6791Middleware.FinallyCalls - finals).ShouldBe(1);
    }

    private static Task<IHost> startAsync<[DynamicallyAccessedMembers(MiddlewarePolicy.MiddlewareMembers)] T>()
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.MediatorOnly;
                opts.ApplicationAssembly = typeof(middleware_finally_runs_once_6791).Assembly;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh6791Handler));
                opts.Policies.AddMiddleware<T>(chain => chain.MessageType == typeof(Gh6791Message));
            }).StartAsync(TestContext.Current.CancellationToken);
    }
}

public record Gh6791Message(string Name);

[WolverineIgnore]
public static class Gh6791Handler
{
    public static void Handle(Gh6791Message message)
    {
    }
}

public class TwoBeforesGh6791Middleware
{
    public static int Calls;
    public static int FinallyCalls;

    public void Before(Gh6791Message message) => Interlocked.Increment(ref Calls);

    public void Load(Gh6791Message message)
    {
        Interlocked.Increment(ref Calls);
        if (message.Name == "throw-in-load") throw new DivideByZeroException();
    }

    public void Finally() => Interlocked.Increment(ref FinallyCalls);
}

public class SyncAndAsyncBeforesGh6791Middleware
{
    public static int FinallyCalls;

    public void Before(Gh6791Message message)
    {
    }

    public Task BeforeAsync(Gh6791Message message) => Task.CompletedTask;

    public void Finally() => Interlocked.Increment(ref FinallyCalls);
}
