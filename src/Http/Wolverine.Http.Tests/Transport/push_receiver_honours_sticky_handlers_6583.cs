using System.Collections.Concurrent;
using System.Text.Json;
using Alba;
using Microsoft.AspNetCore.Builder;
using Shouldly;
using Wolverine.Http.Transport;
using Wolverine.Http.Transport.Push;
using Wolverine.Runtime.Serialization;
using Wolverine.Transports.Tcp;
using Wolverine.Util;

namespace Wolverine.Http.Tests.Transport;

/// <summary>
///     GH-6583. A message type with several handler types runs every one of them when it is pushed (GH-6536), but a
///     handler type sticky to the endpoint the message was pushed to runs there alone, as it would on a listener at that
///     endpoint. Every handler type runs when none is sticky to it
/// </summary>
public class push_receiver_honours_sticky_handlers_6583
{
    private const string RouteX = "/_wolverine/push/sticky-x";
    private const string RouteZ = "/_wolverine/push/unbound";

    private static async Task<IAlbaHost> hostWith(DurabilityMode mode)
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = mode;
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(StickyXPushHandler))
                .IncludeType(typeof(StickyYPushHandler));

            opts.ListenAtPort(2731).AddStickyHandler(typeof(StickyXPushHandler));
            opts.ListenAtPort(2732).AddStickyHandler(typeof(StickyYPushHandler));
            opts.StubAllExternalTransports();
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app =>
        {
            app.MapWolverinePushReceiver(RouteX, new WolverineEnvelopePushMapper(typeof(StickyPush)), o =>
            {
                o.AllowAnonymous();
                o.Address = TcpEndpoint.ToUri(2731);
            });

            app.MapWolverinePushReceiver(RouteZ, new WolverineEnvelopePushMapper(typeof(StickyPush)),
                o => o.AllowAnonymous());
        });
    }

    private static Task push(IAlbaHost host, string route, Guid id)
    {
        var envelope = new Envelope
        {
            Id = Guid.NewGuid(),
            MessageType = typeof(StickyPush).ToMessageTypeName(),
            ContentType = "application/json",
            Data = JsonSerializer.SerializeToUtf8Bytes(new StickyPush(id))
        };

        return host.Scenario(x =>
        {
            x.Post.ByteArray(EnvelopeSerializer.Serialize(envelope)).ToUrl(route)
                .ContentType(HttpTransport.EnvelopeContentType);
            x.StatusCodeShouldBe(200);
        });
    }

    [Theory]
    [InlineData(DurabilityMode.Balanced)]
    [InlineData(DurabilityMode.ServerlessWithOutbox)]
    public async Task a_push_to_a_sticky_endpoint_runs_only_the_handler_type_sticky_to_it(DurabilityMode mode)
    {
        await using var host = await hostWith(mode);
        var id = Guid.NewGuid();

        // Before GH-6583: both handler types ran
        await push(host, RouteX, id);

        StickyPushLog.Handled[id].ShouldBe(["x"]);
    }

    [Theory]
    [InlineData(DurabilityMode.Balanced)]
    [InlineData(DurabilityMode.ServerlessWithOutbox)]
    public async Task a_push_to_an_endpoint_no_handler_type_is_sticky_to_runs_every_handler_type(DurabilityMode mode)
    {
        await using var host = await hostWith(mode);
        var id = Guid.NewGuid();

        await push(host, RouteZ, id);

        StickyPushLog.Handled[id].OrderBy(x => x).ShouldBe(["x", "y"]);
    }
}

public record StickyPush(Guid Id);

public static class StickyPushLog
{
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> Handled = new();

    public static void Record(Guid id, string handler) => Handled.GetOrAdd(id, _ => new()).Enqueue(handler);
}

public static class StickyXPushHandler
{
    public static void Handle(StickyPush message) => StickyPushLog.Record(message.Id, "x");
}

public static class StickyYPushHandler
{
    public static void Handle(StickyPush message) => StickyPushLog.Record(message.Id, "y");
}
