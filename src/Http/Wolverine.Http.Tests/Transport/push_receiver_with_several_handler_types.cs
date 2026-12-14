using System.Collections.Concurrent;
using System.Text.Json;
using Alba;
using IntegrationTests;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Wolverine.Postgresql;
using Microsoft.AspNetCore.Builder;
using Shouldly;
using Wolverine.ErrorHandling;
using Wolverine.Http.Transport;
using Wolverine.Http.Transport.Push;
using Wolverine.Runtime.Serialization;
using Wolverine.Util;

namespace Wolverine.Http.Tests.Transport;

/// <summary>
///     Since 7.0 a message type handled by two handler types has one handler chain per handler type. A message pushed
///     to the push receiver (GH-5016) has to reach both of them, as it would through a listener on the same broker
///     subscription, which relays it to each handler type's local queue (GH-5137)
/// </summary>
public class push_receiver_with_several_handler_types
{
    private const string Route = "/_wolverine/push/shared";

    private static async Task<IAlbaHost> hostWith(Action<WolverineOptions>? configure = null, bool deduplicate = false)
    {
        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Discovery.DisableConventionalDiscovery()
                .IncludeType(typeof(SharedPushFirstHandler))
                .IncludeType(typeof(SharedPushSecondHandler));

            configure?.Invoke(opts);
        });

        builder.Services.AddWolverineHttp();

        return await AlbaHost.For(builder, app =>
        {
            app.MapWolverinePushReceiver(Route, new WolverineEnvelopePushMapper(typeof(SharedPush)), o =>
            {
                o.AllowAnonymous();
                o.DeduplicateWithInbox = deduplicate;
            });
        });
    }

    private static async Task<IAlbaHost> deduplicatingHost()
    {
        var host = await hostWith(opts =>
        {
            opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;
            opts.OnException<SharedPushFailure>().Requeue();
            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "push_several_handlers");
            opts.Services.AddResourceSetupOnStartup();
        }, deduplicate: true);

        await host.ResetResourceState(TestContext.Current.CancellationToken);
        return host;
    }

    private static Task<IScenarioResult> push(IAlbaHost host, Guid id, int status = 200, Guid? envelopeId = null)
    {
        var envelope = new Envelope
        {
            Id = envelopeId ?? Guid.NewGuid(),
            MessageType = typeof(SharedPush).ToMessageTypeName(),
            ContentType = "application/json",
            Data = JsonSerializer.SerializeToUtf8Bytes(new SharedPush(id))
        };

        return host.Scenario(x =>
        {
            x.Post.ByteArray(EnvelopeSerializer.Serialize(envelope)).ToUrl(Route)
                .ContentType(HttpTransport.EnvelopeContentType);
            x.StatusCodeShouldBe(status);
        });
    }

    [Fact]
    public async Task runs_every_handler_type_of_the_pushed_message()
    {
        await using var host = await hostWith();
        var id = Guid.NewGuid();

        // 7.0.1: 500, NoHandlerForEndpointException from MultipleChainInvoker.ExecuteAsync
        await push(host, id);

        SharedPushLog.Handled[id].OrderBy(x => x).ShouldBe(["first", "second"]);
    }

    [Fact]
    public async Task runs_every_handler_type_of_the_pushed_message_under_serverless_with_outbox()
    {
        await using var host = await hostWith(opts => opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox);
        var id = Guid.NewGuid();

        await push(host, id);

        SharedPushLog.Handled[id].OrderBy(x => x).ShouldBe(["first", "second"]);
    }

    [Fact]
    public async Task a_failing_handler_type_asks_for_a_redelivery_after_the_others_ran()
    {
        await using var host = await hostWith(opts =>
            opts.OnException<SharedPushFailure>().Requeue());
        var id = Guid.NewGuid();
        SharedPushLog.FailSecond[id] = true;

        await push(host, id, 500);

        SharedPushLog.Handled[id].ShouldBe(["first"]);
    }

    [Fact]
    public async Task with_inbox_deduplication_a_redelivery_runs_only_the_handler_type_that_asked_for_it()
    {
        await using var host = await deduplicatingHost();
        var id = Guid.NewGuid();
        var envelopeId = Guid.NewGuid();
        SharedPushLog.FailSecond[id] = true;

        await push(host, id, 500, envelopeId);
        SharedPushLog.Handled[id].ShouldBe(["first"]);

        // Pub/Sub redelivers the same message
        SharedPushLog.FailSecond.TryRemove(id, out _);
        await push(host, id, 200, envelopeId);
        SharedPushLog.Handled[id].ShouldBe(["first", "second"]);

        // And a redelivery of a message both handler types handled runs neither again
        await push(host, id, 200, envelopeId);
        SharedPushLog.Handled[id].ShouldBe(["first", "second"]);
    }
}

public record SharedPush(Guid Id);

public class SharedPushFailure : Exception;

public static class SharedPushLog
{
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> Handled = new();
    public static readonly ConcurrentDictionary<Guid, bool> FailSecond = new();

    public static void Record(Guid id, string handler) => Handled.GetOrAdd(id, _ => new()).Enqueue(handler);
}

public static class SharedPushFirstHandler
{
    public static void Handle(SharedPush message) => SharedPushLog.Record(message.Id, "first");
}

public static class SharedPushSecondHandler
{
    public static void Handle(SharedPush message)
    {
        if (SharedPushLog.FailSecond.ContainsKey(message.Id)) throw new SharedPushFailure();
        SharedPushLog.Record(message.Id, "second");
    }
}
