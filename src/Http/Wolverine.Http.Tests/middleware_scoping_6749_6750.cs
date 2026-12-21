using Alba;
using JasperFx;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Attributes;

namespace Wolverine.Http.Tests;

/// <summary>
///     GH-6749 and GH-6750. One method that is both an HTTP endpoint and a message handler, with middleware scoped to
///     one side. <c>[Middleware(..., Scoping = ...)]</c> ignored its Scoping, and a middleware class registered through
///     a policy had every scoped method applied to both sides.
/// </summary>
public class middleware_scoping_6749_6750
{
    private static async Task<IAlbaHost> startAsync(Action<WolverineOptions>? configureMessaging,
        Action<WolverineHttpOptions>? configureHttp)
    {
        ScopedMiddleware6750.Calls.Clear();

        var builder = WebApplication.CreateBuilder([]);

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.MediatorOnly;
            opts.Discovery.DisableConventionalDiscovery();
            opts.Discovery.IncludeAssembly(typeof(middleware_scoping_6749_6750).Assembly);
            opts.Discovery.IncludeType(typeof(Scoped6750Endpoint));
            opts.Discovery.IncludeType(typeof(AttributeScoped6749Endpoint));

            configureMessaging?.Invoke(opts);
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app => app.MapWolverineEndpoints(opts =>
        {
            opts.CustomizeHttpEndpointDiscovery(q => q.Excludes.WithCondition("Not a GH-6749/6750 endpoint",
                type => type != typeof(Scoped6750Endpoint) && type != typeof(AttributeScoped6749Endpoint)));

            configureHttp?.Invoke(opts);
        }));
    }

    private static async Task<string[]> callsOverHttpAsync(IAlbaHost host, string url, object body)
    {
        ScopedMiddleware6750.Calls.Clear();
        await host.Scenario(x =>
        {
            x.Post.Json(body).ToUrl(url);
            x.StatusCodeShouldBeSuccess();
        });

        return distinct();
    }

    // Which methods ran, not how often: a middleware class's Finally methods wrap each of its Before methods, so a
    // class with two Before methods on a chain runs its Finally methods twice. That is not what these tests are about
    private static string[] distinct()
    {
        lock (ScopedMiddleware6750.Calls)
        {
            return ScopedMiddleware6750.Calls.Distinct().ToArray();
        }
    }

    private static async Task<string[]> callsAsMessageAsync(IAlbaHost host, object message)
    {
        ScopedMiddleware6750.Calls.Clear();
        await host.MessageBus().InvokeAsync(message);
        return distinct();
    }

    [Fact]
    public async Task policy_registered_middleware_applies_only_the_methods_scoped_to_each_side()
    {
        await using var host = await startAsync(
            opts => opts.Policies.AddMiddleware(typeof(ScopedMiddleware6750)),
            opts => opts.AddMiddleware(typeof(ScopedMiddleware6750)));

        (await callsOverHttpAsync(host, "/gh-6750/scoped", new Scoped6750Command(false)))
            .ShouldBe(["before:http", "before:any", "handled", "after:http", "after:any", "finally:http", "finally:any"],
                ignoreOrder: true);

        (await callsAsMessageAsync(host, new Scoped6750Command(false)))
            .ShouldBe(["before:message", "before:any", "handled", "after:message", "after:any", "finally:message", "finally:any"],
                ignoreOrder: true);
    }

    [Fact]
    public async Task policy_registered_on_exception_methods_apply_only_to_their_own_side()
    {
        await using var host = await startAsync(
            opts => opts.Policies.AddMiddleware(typeof(ScopedMiddleware6750)),
            opts => opts.AddMiddleware(typeof(ScopedMiddleware6750)));

        var overHttp = await callsOverHttpAsync(host, "/gh-6750/scoped", new Scoped6750Command(true));
        overHttp.ShouldContain("on-exception:http");
        overHttp.ShouldNotContain("on-exception:message");

        var asMessage = await callsAsMessageAsync(host, new Scoped6750Command(true));
        asMessage.ShouldContain("on-exception:message");
        asMessage.ShouldNotContain("on-exception:http");
    }

    [Fact]
    public async Task message_type_policy_applies_only_the_methods_scoped_to_message_handlers()
    {
        await using var host = await startAsync(
            opts => opts.Policies.ForMessagesOfType<IScoped6750Message>().AddMiddleware(typeof(MessageTypeScopedMiddleware6750)),
            null);

        (await callsAsMessageAsync(host, new Scoped6750Command(false)))
            .ShouldBe(["by-type-before:message", "handled"], ignoreOrder: true);
    }

    [Fact]
    public async Task middleware_attribute_scoped_to_http_endpoints_only_runs_over_http()
    {
        await using var host = await startAsync(null, null);

        (await callsOverHttpAsync(host, "/gh-6749/http-only", new AttributeScoped6749Command("http")))
            .ShouldBe(["attribute:http-only", "handled:6749"], ignoreOrder: true);

        (await callsAsMessageAsync(host, new AttributeScoped6749Command("message")))
            .ShouldBe(["handled:6749"]);
    }

    [Fact]
    public async Task middleware_attribute_scoped_to_message_handlers_only_runs_as_a_message()
    {
        await using var host = await startAsync(null, null);

        (await callsOverHttpAsync(host, "/gh-6749/message-only", new AttributeScoped6749OtherCommand("http")))
            .ShouldBe(["handled:6749-other"]);

        (await callsAsMessageAsync(host, new AttributeScoped6749OtherCommand("message")))
            .ShouldBe(["attribute:message-only", "handled:6749-other"], ignoreOrder: true);
    }
}

public interface IScoped6750Message;

public record Scoped6750Command(bool Fail) : IScoped6750Message;

public class Scoped6750Failure() : Exception("Failing so the OnException methods run");

public static class Scoped6750Endpoint
{
    [WolverinePost("/gh-6750/scoped")]
    public static void Handle(Scoped6750Command command)
    {
        ScopedMiddleware6750.Record("handled");
        if (command.Fail) throw new Scoped6750Failure();
    }
}

#region sample_middleware_methods_scoped_to_each_side

public static class ScopedMiddleware6750
{
    public static readonly List<string> Calls = [];

    public static void Record(string call)
    {
        lock (Calls)
        {
            Calls.Add(call);
        }
    }

    [WolverineBefore(MiddlewareScoping.HttpEndpoints)]
    public static void BeforeHttp() => Record("before:http");

    [WolverineBefore(MiddlewareScoping.MessageHandlers)]
    public static void BeforeMessage() => Record("before:message");

    public static void Before() => Record("before:any");

    [WolverineAfter(MiddlewareScoping.HttpEndpoints)]
    public static void AfterHttp() => Record("after:http");

    [WolverineAfter(MiddlewareScoping.MessageHandlers)]
    public static void AfterMessage() => Record("after:message");

    public static void After() => Record("after:any");

    [WolverineFinally(MiddlewareScoping.HttpEndpoints)]
    public static void FinallyHttp() => Record("finally:http");

    [WolverineFinally(MiddlewareScoping.MessageHandlers)]
    public static void FinallyMessage() => Record("finally:message");

    public static void Finally() => Record("finally:any");

    [WolverineOnException(MiddlewareScoping.HttpEndpoints)]
    public static void OnExceptionHttp(Scoped6750Failure failure) => Record("on-exception:http");

    [WolverineOnException(MiddlewareScoping.MessageHandlers)]
    public static void OnExceptionMessage(Scoped6750Failure failure) => Record("on-exception:message");
}

#endregion

public static class MessageTypeScopedMiddleware6750
{
    [WolverineBefore(MiddlewareScoping.MessageHandlers)]
    public static void BeforeMessage(IScoped6750Message message) => ScopedMiddleware6750.Record("by-type-before:message");

    [WolverineBefore(MiddlewareScoping.HttpEndpoints)]
    public static void BeforeHttp(IScoped6750Message message) => ScopedMiddleware6750.Record("by-type-before:http");
}

public static class HttpOnlyMiddleware6749
{
    public static void Before() => ScopedMiddleware6750.Record("attribute:http-only");
}

public static class MessageOnlyMiddleware6749
{
    public static void Before() => ScopedMiddleware6750.Record("attribute:message-only");
}

public record AttributeScoped6749Command(string Name);

public record AttributeScoped6749OtherCommand(string Name);

#region sample_middleware_attribute_with_scoping

public static class AttributeScoped6749Endpoint
{
    [WolverinePost("/gh-6749/http-only")]
    [Middleware(typeof(HttpOnlyMiddleware6749), Scoping = MiddlewareScoping.HttpEndpoints)]
    public static void Handle(AttributeScoped6749Command command) => ScopedMiddleware6750.Record("handled:6749");

    [WolverinePost("/gh-6749/message-only")]
    [Middleware(typeof(MessageOnlyMiddleware6749), Scoping = MiddlewareScoping.MessageHandlers)]
    public static void Handle(AttributeScoped6749OtherCommand command) => ScopedMiddleware6750.Record("handled:6749-other");
}

#endregion
