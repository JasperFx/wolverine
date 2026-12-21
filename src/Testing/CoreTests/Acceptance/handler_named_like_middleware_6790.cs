using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Acceptance;

// GH-6790. A message handler marked [WolverineHandler] whose name is a middleware convention (Validate, Load, Before,
// Finally, ...) is a handler, never middleware of the other handlers in its class. It used to be woven in front of
// them, and into its own chain a second time
public class handler_named_like_middleware_6790
{
    [Fact]
    public async Task a_sibling_handler_does_not_run_the_validate_handler()
    {
        using var host = await startAsync(typeof(ValidateGh6790Handler));
        var before = ValidateGh6790Handler.ValidateCalls;

        await host.InvokeMessageAndWaitAsync(new Gh6790Ship("one"));

        ValidateGh6790Handler.ValidateCalls.ShouldBe(before);

        var source = host.GetRuntime().Handlers.ChainFor<Gh6790Ship>()!.SourceCode!;
        source.ShouldNotContain("Validate(", Case.Sensitive, source);
    }

    [Fact]
    public async Task the_validate_handler_runs_once()
    {
        using var host = await startAsync(typeof(ValidateGh6790Handler));
        var before = ValidateGh6790Handler.ValidateCalls;

        await host.InvokeMessageAndWaitAsync(new Gh6790ValidateAddress("two"));

        (ValidateGh6790Handler.ValidateCalls - before).ShouldBe(1);
    }

    [Fact]
    public async Task a_handler_named_finally_is_not_the_finally_of_its_siblings()
    {
        using var host = await startAsync(typeof(FinallyGh6790Handler));
        var before = FinallyGh6790Handler.FinallyCalls;

        await host.InvokeMessageAndWaitAsync(new Gh6790Ship("three"));
        FinallyGh6790Handler.FinallyCalls.ShouldBe(before);

        await host.InvokeMessageAndWaitAsync(new Gh6790Archive("four"));
        (FinallyGh6790Handler.FinallyCalls - before).ShouldBe(1);
    }

    [Fact]
    public async Task a_plain_validate_method_is_still_middleware_of_its_class()
    {
        using var host = await startAsync(typeof(PlainValidateGh6790Handler));
        var before = PlainValidateGh6790Handler.ValidateCalls;

        await host.InvokeMessageAndWaitAsync(new Gh6790Ship("five"));

        (PlainValidateGh6790Handler.ValidateCalls - before).ShouldBe(1);
    }

    private static Task<IHost> startAsync(Type handlerType)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.MediatorOnly;
                opts.ApplicationAssembly = typeof(handler_named_like_middleware_6790).Assembly;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(handlerType);
            }).StartAsync(TestContext.Current.CancellationToken);
    }
}

public record Gh6790Ship(string Name);

public record Gh6790ValidateAddress(string Name);

public record Gh6790Archive(string Name);

[WolverineIgnore]
public static class ValidateGh6790Handler
{
    public static int ValidateCalls;

    public static void Handle(Gh6790Ship command)
    {
    }

    // A handler for its own message. Before GH-6790 the Gh6790Ship chain adopted it as before-middleware, and could
    // not even supply its argument
    [WolverineHandler]
    public static void Validate(Gh6790ValidateAddress command) => Interlocked.Increment(ref ValidateCalls);
}

[WolverineIgnore]
public static class FinallyGh6790Handler
{
    public static int FinallyCalls;

    public static void Handle(Gh6790Ship command)
    {
    }

    [WolverineHandler]
    public static void Finally(Gh6790Archive command) => Interlocked.Increment(ref FinallyCalls);
}

[WolverineIgnore]
public static class PlainValidateGh6790Handler
{
    public static int ValidateCalls;

    // No [WolverineHandler]: this one is middleware, as it always was
    public static void Validate(Gh6790Ship command) => Interlocked.Increment(ref ValidateCalls);

    public static void Handle(Gh6790Ship command)
    {
    }
}
