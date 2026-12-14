using JasperFx.CodeGeneration.Frames;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;
using Xunit;

namespace CoreTests.Acceptance;

// GH-6582: Authorize / AuthorizeAsync are more names for the Before / Validate convention, nothing else. Same
// discovery, return values, ordering and codegen, on a handler type or on a middleware type.
public class authorize_method_convention_6582
{
    private static async Task<IHost> startHost(Action<WolverineOptions>? configure = null)
    {
        return await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(AuthorizedOrderHandler))
                    .IncludeType(typeof(AsyncAuthorizedOrderHandler))
                    .IncludeType(typeof(OrderedChecksHandler))
                    .IncludeType(typeof(AuditedOrderHandler))
                    .IncludeType(typeof(SimplyAuthorizedOrderHandler));

                configure?.Invoke(opts);
            })
            .StartAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task an_authorize_method_lets_an_allowed_message_through()
    {
        using var host = await startHost();
        AuthorizedOrderHandler.Handled = false;

        await host.InvokeMessageAndWaitAsync(new AuthorizedOrder("admin"));

        AuthorizedOrderHandler.Handled.ShouldBeTrue();
    }

    [Fact]
    public async Task an_authorize_method_stops_a_refused_message()
    {
        using var host = await startHost();
        AuthorizedOrderHandler.Handled = false;

        await host.InvokeMessageAndWaitAsync(new AuthorizedOrder("guest"));

        AuthorizedOrderHandler.Handled.ShouldBeFalse();
    }

    [Fact]
    public async Task authorize_async_is_the_async_form()
    {
        using var host = await startHost();

        AsyncAuthorizedOrderHandler.Handled = false;
        await host.InvokeMessageAndWaitAsync(new AsyncAuthorizedOrder("guest"));
        AsyncAuthorizedOrderHandler.Handled.ShouldBeFalse();

        await host.InvokeMessageAndWaitAsync(new AsyncAuthorizedOrder("admin"));
        AsyncAuthorizedOrderHandler.Handled.ShouldBeTrue();
    }

    [Fact]
    public async Task authorize_runs_in_declaration_order_with_the_other_before_methods()
    {
        using var host = await startHost();
        OrderedChecksHandler.Calls.Clear();

        await host.InvokeMessageAndWaitAsync(new OrderedChecks(true));
        OrderedChecksHandler.Calls.ShouldBe(["Before", "Authorize", "Validate", "Handle"]);

        // A refusal stops everything declared after it, exactly as a Before or Validate refusal does
        OrderedChecksHandler.Calls.Clear();
        await host.InvokeMessageAndWaitAsync(new OrderedChecks(false));
        OrderedChecksHandler.Calls.ShouldBe(["Before", "Authorize"]);
    }

    [Fact]
    public async Task an_authorize_method_on_a_middleware_type()
    {
        // A middleware type with nothing but an Authorize method is valid middleware
        using var host = await startHost(opts =>
            opts.Policies.AddMiddleware<OrderAuthorizationMiddleware>(chain =>
                chain.MessageType == typeof(AuditedOrder)));

        AuditedOrderHandler.Handled = false;
        await host.InvokeMessageAndWaitAsync(new AuditedOrder("guest"));
        AuditedOrderHandler.Handled.ShouldBeFalse();

        await host.InvokeMessageAndWaitAsync(new AuditedOrder("admin"));
        AuditedOrderHandler.Handled.ShouldBeTrue();
    }

    [Fact]
    public async Task authorize_takes_the_simple_validation_return_value_as_validate_does()
    {
        using var host = await startHost();

        SimplyAuthorizedOrderHandler.Handled = false;
        await host.InvokeMessageAndWaitAsync(new SimplyAuthorizedOrder("guest"));
        SimplyAuthorizedOrderHandler.Handled.ShouldBeFalse();

        await host.InvokeMessageAndWaitAsync(new SimplyAuthorizedOrder("admin"));
        SimplyAuthorizedOrderHandler.Handled.ShouldBeTrue();
    }

    [Fact]
    public async Task authorize_is_woven_in_as_a_middleware_method_call()
    {
        using var host = await startHost();

        // The chain's middleware is only woven in when it is compiled, which the first message does
        await host.InvokeMessageAndWaitAsync(new AuthorizedOrder("admin"));

        var chain = host.Services.GetRequiredService<HandlerGraph>().ChainFor<AuthorizedOrder>()!;
        chain.Middleware.OfType<MethodCall>()
            .ShouldContain(x => x.Method.Name == "Authorize" && x.HandlerType == typeof(AuthorizedOrderHandler));
    }
}

#region sample_authorize_method_on_a_message_handler

public record AuthorizedOrder(string User);

public static class AuthorizedOrderHandler
{
    // Exactly what a method named Before or Validate would do; the name only says what it is for
    public static HandlerContinuation Authorize(AuthorizedOrder order)
        => order.User == "admin" ? HandlerContinuation.Continue : HandlerContinuation.Stop;

    public static void Handle(AuthorizedOrder order) => Handled = true;

    public static bool Handled { get; set; }
}

#endregion

public record AsyncAuthorizedOrder(string User);

public static class AsyncAuthorizedOrderHandler
{
    public static Task<HandlerContinuation> AuthorizeAsync(AsyncAuthorizedOrder order)
        => Task.FromResult(order.User == "admin" ? HandlerContinuation.Continue : HandlerContinuation.Stop);

    public static void Handle(AsyncAuthorizedOrder order) => Handled = true;

    public static bool Handled { get; set; }
}

public record OrderedChecks(bool Allowed);

public static class OrderedChecksHandler
{
    public static readonly List<string> Calls = [];

    public static void Before() => Calls.Add("Before");

    public static HandlerContinuation Authorize(OrderedChecks message)
    {
        Calls.Add("Authorize");
        return message.Allowed ? HandlerContinuation.Continue : HandlerContinuation.Stop;
    }

    public static HandlerContinuation Validate()
    {
        Calls.Add("Validate");
        return HandlerContinuation.Continue;
    }

    public static void Handle(OrderedChecks message) => Calls.Add("Handle");
}

public record AuditedOrder(string User);

public static class AuditedOrderHandler
{
    public static void Handle(AuditedOrder order) => Handled = true;

    public static bool Handled { get; set; }
}

public class OrderAuthorizationMiddleware
{
    public static HandlerContinuation Authorize(AuditedOrder order)
        => order.User == "admin" ? HandlerContinuation.Continue : HandlerContinuation.Stop;
}

public record SimplyAuthorizedOrder(string User);

public static class SimplyAuthorizedOrderHandler
{
    // A non-empty list of messages stops the handler, as it does from Validate
    public static IEnumerable<string> Authorize(SimplyAuthorizedOrder order)
    {
        if (order.User != "admin") yield return "Only an admin may place this order";
    }

    public static void Handle(SimplyAuthorizedOrder order) => Handled = true;

    public static bool Handled { get; set; }
}
