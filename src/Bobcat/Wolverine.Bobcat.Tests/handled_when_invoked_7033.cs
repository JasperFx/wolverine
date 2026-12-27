using Microsoft.Extensions.Hosting;

namespace Wolverine.Bobcat.Tests.HandledWhenInvoked;

// GH-7033. ThenHandled for a message that was invoked rather than sent through a queue. An invoked message gets no
// MessageSucceeded record, only ExecutionFinished, and a handler that threw left an ExecutionFinished record without its
// exception. So ThenHandled<T>() passed for a handler that threw, and ThenHandled<T>(service) failed for one that worked.
// A gRPC service that Wolverine generates invokes its message the same way.

public record ProcessCall;
public record RefuseCall;

public class CallRefused() : Exception("The call was refused");

public static class CallHandlers
{
    public static void Handle(ProcessCall message)
    {
    }

    public static void Handle(RefuseCall message) => throw new CallRefused();
}

public sealed class CallsHost : IAsyncLifetime
{
    public IHost Host { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        Host = await Microsoft.Extensions.Hosting.Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "calls";
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(CallHandlers));
            })
            .StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await Host.StopAsync();
        Host.Dispose();
    }
}

public class handled_when_invoked(CallsHost app) : WolverineSpec(app.Host), IClassFixture<CallsHost>
{
    [Fact]
    public async Task an_invoked_message_whose_handler_threw_was_not_handled()
    {
        await WhenTracked("a call that is refused, and whose caller catches it", async bus =>
        {
            try
            {
                await bus.InvokeAsync(new RefuseCall());
            }
            catch (CallRefused)
            {
            }
        });

        // The caller handled the exception, so the act itself did not fail
        LastAct.Error.ShouldBeNull();

        Should.Throw<SpecificationFailedException>(() => ThenHandled<RefuseCall>())
            .Message.ShouldContain("CallRefused");
        Should.Throw<SpecificationFailedException>(() => ThenHandled<RefuseCall>("calls"))
            .Message.ShouldContain("CallRefused");

        // Its handler still ran
        Should.Throw<SpecificationFailedException>(() => ThenNotHandled<RefuseCall>());
    }

    [Fact]
    public async Task an_invoked_message_that_worked_was_handled_by_its_service()
    {
        await WhenTracked("a call that works", bus => bus.InvokeAsync(new ProcessCall()));

        ThenHandled<ProcessCall>();
        ThenHandled<ProcessCall>("calls");

        Should.Throw<SpecificationFailedException>(() => ThenHandled<ProcessCall>("elsewhere"))
            .Message.ShouldContain("it ran only in calls");
    }

    [Fact]
    public async Task a_queued_message_is_judged_as_before()
    {
        await WhenPublished(new ProcessCall());

        ThenHandled<ProcessCall>();
        ThenHandled<ProcessCall>("calls");
    }
}
