using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Middleware;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Acceptance;

/// <summary>
/// GH-7032. A Before with Finally methods is wrapped in a try/finally, and the OutgoingMessages it returned were
/// only sent when it wasn't.
/// </summary>
public class messages_from_middleware_with_finally_7032
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task messages_beside_a_stop_check_are_sent(bool stop)
    {
        using var host = await startAsync(opts => add<StoppingGh7032Middleware>(opts));

        var tracked = await host.InvokeMessageAndWaitAsync(new Gh7032Command(stop));

        tracked.Executed.SingleMessage<Gh7032Note>().Text.ShouldBe("stopping");
        tracked.Executed.MessagesOf<Gh7032Handled>().Count().ShouldBe(stop ? 0 : 1);
        tracked.Executed.SingleMessage<Gh7032Final>();
    }

    [Fact]
    public async Task messages_without_a_stop_check_are_sent()
    {
        using var host = await startAsync(opts => add<PlainGh7032Middleware>(opts));

        var tracked = await host.InvokeMessageAndWaitAsync(new Gh7032Command(false));

        tracked.Executed.SingleMessage<Gh7032Note>().Text.ShouldBe("plain");
        tracked.Executed.SingleMessage<Gh7032Handled>();
    }

    [Fact]
    public async Task messages_of_two_such_middlewares_are_sent()
    {
        using var host = await startAsync(opts =>
        {
            add<PlainGh7032Middleware>(opts);
            add<StoppingGh7032Middleware>(opts);
        });

        var tracked = await host.InvokeMessageAndWaitAsync(new Gh7032Command(true));

        tracked.Executed.MessagesOf<Gh7032Note>().Select(x => x.Text).Order().ShouldBe(["plain", "stopping"]);
        tracked.Executed.MessagesOf<Gh7032Handled>().ShouldBeEmpty();
    }

    // The names of the variables could collide, with or without a Finally
    [Fact]
    public async Task messages_of_middlewares_with_and_without_a_finally_are_sent()
    {
        using var host = await startAsync(opts =>
        {
            add<WithoutFinallyGh7032Middleware>(opts);
            add<PlainGh7032Middleware>(opts);
            add<AlsoWithoutFinallyGh7032Middleware>(opts);
        });

        var tracked = await host.InvokeMessageAndWaitAsync(new Gh7032Command(false));

        tracked.Executed.MessagesOf<Gh7032Note>().Select(x => x.Text).Order().ShouldBe(["also without", "plain", "without"]);
    }

    // [Middleware] on a handler is applied apart from the policies, and must not reuse the names they gave
    [Theory]
    [InlineData(typeof(PlainGh7032Middleware), typeof(AttributedGh7032Handler))]
    [InlineData(typeof(PlainGh7032Middleware), typeof(AttributedWithFinallyGh7032Handler))]
    [InlineData(typeof(WithoutFinallyGh7032Middleware), typeof(AttributedGh7032Handler))]
    [InlineData(typeof(WithoutFinallyGh7032Middleware), typeof(AttributedWithFinallyGh7032Handler))]
    public async Task messages_of_a_policy_and_an_attribute_are_sent(Type middleware, Type handler)
    {
        using var host = await startAsync(opts =>
        {
            opts.Discovery.IncludeType(handler);
            opts.Policies.AddMiddleware(middleware, chain => chain.HandlerCalls().Any(x => x.HandlerType == handler));
        });

        object command = handler == typeof(AttributedGh7032Handler)
            ? new AttributedGh7032Command(false)
            : new AttributedWithFinallyGh7032Command(false);

        var tracked = await host.InvokeMessageAndWaitAsync(command);

        tracked.Executed.MessagesOf<Gh7032Note>().Select(x => x.Text).Order()
            .ShouldBe(["attribute", middleware == typeof(PlainGh7032Middleware) ? "plain" : "without"]);
    }

    private static void add<[DynamicallyAccessedMembers(MiddlewarePolicy.MiddlewareMembers)] T>(WolverineOptions opts)
        => opts.Policies.AddMiddleware<T>(chain => chain.MessageType == typeof(Gh7032Command));

    private static Task<IHost> startAsync(Action<WolverineOptions> configure)
    {
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ApplicationAssembly = typeof(messages_from_middleware_with_finally_7032).Assembly;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Gh7032Handler));
                configure(opts);
            }).StartAsync(TestContext.Current.CancellationToken);
    }
}

public record Gh7032Command(bool Stop);

public record AttributedGh7032Command(bool Stop);

public record AttributedWithFinallyGh7032Command(bool Stop);

public record Gh7032Note(string Text);

public record Gh7032Handled;

public record Gh7032Final;

[WolverineIgnore]
public static class Gh7032Handler
{
    public static Gh7032Handled Handle(Gh7032Command command) => new();

    public static void Handle(Gh7032Note note)
    {
    }

    public static void Handle(Gh7032Handled handled)
    {
    }

    public static void Handle(Gh7032Final final)
    {
    }
}

[WolverineIgnore]
public static class AttributedGh7032Handler
{
    [Middleware(typeof(AttributeGh7032Middleware))]
    public static void Handle(AttributedGh7032Command command)
    {
    }
}

[WolverineIgnore]
public static class AttributedWithFinallyGh7032Handler
{
    [Middleware(typeof(AttributeWithFinallyGh7032Middleware))]
    public static void Handle(AttributedWithFinallyGh7032Command command)
    {
    }
}

[WolverineIgnore]
public class AttributeGh7032Middleware
{
    public static OutgoingMessages Before() => [new Gh7032Note("attribute")];
}

[WolverineIgnore]
public class AttributeWithFinallyGh7032Middleware
{
    public static OutgoingMessages Before() => [new Gh7032Note("attribute")];

    public static void Finally()
    {
    }
}

[WolverineIgnore]
public class StoppingGh7032Middleware
{
    public static (HandlerContinuation, OutgoingMessages) Before(Gh7032Command command)
        => (command.Stop ? HandlerContinuation.Stop : HandlerContinuation.Continue, [new Gh7032Note("stopping")]);

    public static ValueTask Finally(IMessageContext context) => context.PublishAsync(new Gh7032Final());
}

[WolverineIgnore]
public class PlainGh7032Middleware
{
    public static OutgoingMessages Before() => [new Gh7032Note("plain")];

    public static void Finally()
    {
    }
}

[WolverineIgnore]
public class WithoutFinallyGh7032Middleware
{
    public static OutgoingMessages Before() => [new Gh7032Note("without")];
}

[WolverineIgnore]
public class AlsoWithoutFinallyGh7032Middleware
{
    public static OutgoingMessages Before(Gh7032Command command) => [new Gh7032Note("also without")];
}
