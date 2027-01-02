using System.Net;
using System.Text;
using System.Text.Json;
using Alba;
using IntegrationTests;
using JasperFx.Resources;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;
using Wolverine.Attributes;
using Wolverine.EntityFrameworkCore;
using Wolverine.Http.Transport.Push;
using Wolverine.Postgresql;
using Wolverine.Runtime;
using Wolverine.Util;
using WolverineWebApi;

namespace Wolverine.Http.Tests.Transport;

/// <summary>
///     GH-7172. Under <see cref="PushReceiverOptions.DeduplicateWithInbox" /> the message's inbox row exists before its handler
///     runs. A transactional EF Core handler's commit has to mark that row as handled. Inserting a second row for the
///     same id rolls the handler's work back, while the broker is still told the message was handled
/// </summary>
public class push_receiver_inbox_claim_with_ef_core_transaction_7172
{
    private const string Route = "/_wolverine/push/claimed-ef";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static async Task<IAlbaHost> hostWith(params Type[] handlerTypes)
    {
        var builder = WebApplication.CreateBuilder([]);

        builder.Services.AddDbContextWithWolverineIntegration<ItemsDbContext>(x =>
            x.UseNpgsql(Servers.PostgresConnectionString));

        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.ServerlessWithOutbox;

            opts.Discovery.DisableConventionalDiscovery();
            foreach (var handlerType in handlerTypes) opts.Discovery.IncludeType(handlerType);

            opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, "push_claim_ef");
            opts.UseEntityFrameworkCoreTransactions();
            opts.UseEntityFrameworkCoreWolverineManagedMigrations();
        });

        builder.Services.AddResourceSetupOnStartup();
        builder.Services.AddWolverineHttp();

        var host = await AlbaHost.For(builder, app =>
        {
            app.MapWolverinePushReceiver(Route, new StoreItemPushMapper(), o =>
            {
                o.AllowAnonymous();
                o.DeduplicateWithInbox = true;
            });
        });

        await host.ResetResourceState(Token);
        return host;
    }

    private static async Task<HttpStatusCode> push(IAlbaHost host, Guid id)
    {
        var body = new StringContent(JsonSerializer.Serialize(new StoreItemPush(id)), Encoding.UTF8, "application/json");
        var response = await host.Server.CreateClient().PostAsync(Route, body, Token);
        return response.StatusCode;
    }

    private static async Task<string[]> itemNamesFor(IAlbaHost host, Guid id)
    {
        using var scope = host.Services.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<ItemsDbContext>();
        return await dbContext.Items.Where(x => x.Name!.EndsWith(id.ToString())).Select(x => x.Name!)
            .OrderBy(x => x).ToArrayAsync(Token);
    }

    private static async Task allRowsShouldBeHandled(IAlbaHost host, int count)
    {
        var rows = await host.Services.GetRequiredService<IWolverineRuntime>().Storage.Admin.AllIncomingAsync();
        rows.Count.ShouldBe(count);
        rows.ShouldAllBe(x => x.Status == EnvelopeStatus.Handled);
    }

    [Fact]
    public async Task the_work_of_a_transactional_handler_is_committed()
    {
        await using var host = await hostWith(typeof(FirstStoreItemPushHandler));
        var id = Guid.NewGuid();

        (await push(host, id)).ShouldBe(HttpStatusCode.OK);

        (await itemNamesFor(host, id)).ShouldBe([$"first-{id}"]);
        await allRowsShouldBeHandled(host, 1);

        // And a redelivery is still recognized
        (await push(host, id)).ShouldBe(HttpStatusCode.OK);
        (await itemNamesFor(host, id)).ShouldBe([$"first-{id}"]);
    }

    [Fact]
    public async Task the_work_of_every_transactional_handler_type_is_committed()
    {
        await using var host = await hostWith(typeof(FirstStoreItemPushHandler), typeof(SecondStoreItemPushHandler));
        var id = Guid.NewGuid();

        (await push(host, id)).ShouldBe(HttpStatusCode.OK);

        (await itemNamesFor(host, id)).ShouldBe([$"first-{id}", $"second-{id}"]);
        await allRowsShouldBeHandled(host, 2);
    }
}

public record StoreItemPush(Guid Id);

public static class FirstStoreItemPushHandler
{
    [Transactional]
    public static void Handle(StoreItemPush message, ItemsDbContext dbContext) =>
        dbContext.Items.Add(new Item { Id = Guid.NewGuid(), Name = $"first-{message.Id}" });
}

public static class SecondStoreItemPushHandler
{
    [Transactional]
    public static void Handle(StoreItemPush message, ItemsDbContext dbContext) =>
        dbContext.Items.Add(new Item { Id = Guid.NewGuid(), Name = $"second-{message.Id}" });
}

public class StoreItemPushMapper : IPushEnvelopeMapper
{
    public async ValueTask<IReadOnlyList<Envelope>> MapAsync(HttpContext context, CancellationToken cancellation)
    {
        using var stream = new MemoryStream();
        await context.Request.Body.CopyToAsync(stream, cancellation);
        var data = stream.ToArray();

        return
        [
            new Envelope
            {
                Id = JsonSerializer.Deserialize<StoreItemPush>(data)!.Id,
                Data = data,
                MessageType = typeof(StoreItemPush).ToMessageTypeName(),
                ContentType = "application/json"
            }
        ];
    }
}
