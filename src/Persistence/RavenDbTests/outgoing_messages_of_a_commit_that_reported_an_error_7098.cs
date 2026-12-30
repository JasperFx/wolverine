using Alba;
using Bobcat;
using JasperFx.Core;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Http;
using Wolverine.RavenDb;
using Wolverine.RavenDb.Internals;
using Wolverine.Tracking;
using Wolverine.Transports.Stub;

namespace RavenDbTests;

/// <summary>
/// GH-7098. A RavenDb session can be saved on the server and still fail on the client. Outside a message handler, in an HTTP
/// endpoint or an <see cref="IRavenDbOutbox" /> of the application's own, nothing sent its outgoing messages before the stale
/// outbox sweep, an hour later by default.
/// </summary>
[Collection("raven")]
public class outgoing_messages_of_a_commit_that_reported_an_error_7098(DatabaseFixture fixture) : IAsyncLifetime
{
    private const string Destination = "gh7098-raven";

    private IDocumentStore theStore = null!;
    private IAlbaHost theHost = null!;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        theStore = fixture.StartRavenStore();

        var builder = WebApplication.CreateBuilder([]);
        builder.Host.UseWolverine(opts =>
        {
            opts.Durability.Mode = DurabilityMode.Solo;
            opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();
            opts.Discovery.DisableConventionalDiscovery();
            opts.Services.AddSingleton(theStore);
            opts.UseRavenDbPersistence();
            opts.Policies.AutoApplyTransactions();
            opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
            opts.PublishMessage<RavenLostReplyHop>().To($"stub://{Destination}");
        });
        builder.Services.AddWolverineHttp();

        theHost = await AlbaHost.For(builder, app =>
        {
            // The same answer whatever environment the tests run in
            app.Use(async (HttpContext context, RequestDelegate next) =>
            {
                try
                {
                    await next(context);
                }
                catch (RavenLostReplyException)
                {
                    context.Response.StatusCode = 500;
                }
            });

            app.MapWolverineEndpoints(opts => opts.CustomizeHttpEndpointDiscovery(q =>
            {
                q.Includes.WithCondition("The GH-7098 endpoint", type => type == typeof(RavenLostReplyEndpoint));
                q.Excludes.WithCondition("Only the GH-7098 endpoint", type => type != typeof(RavenLostReplyEndpoint));
            }));
        });
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.DisposeAsync();
        theStore.Dispose();
    }

    private async Task saveAsync(bool overHttp, RavenLostReplyCommand command)
    {
        if (overHttp)
        {
            await theHost.Scenario(x =>
            {
                x.Post.Json(command).ToUrl("/gh7098/raven");
                x.StatusCodeShouldBe(500);
            });
            return;
        }

        using var session = theStore.OpenAsyncSession();
        var outbox = new RavenDbOutbox(theHost.GetRuntime(), session);
        await RavenLostReplyEndpoint.WriteAsync(command, session, Token);
        await outbox.PublishAsync(new RavenLostReplyHop(command.Id));
        await Should.ThrowAsync<RavenLostReplyException>(() => outbox.SaveChangesAsync(Token));
    }

    private int sent(RavenLostReplyCommand command)
    {
        // A recovered message arrives with its body only
        return theHost.GetRuntime().Options.Transports.GetOrCreate<StubTransport>().Endpoints[Destination].Sent.ToArray()
            .Count(x => x.Message is RavenLostReplyHop hop
                ? hop.Id == command.Id
                : System.Text.Encoding.UTF8.GetString(x.Data!).Contains(command.Id));
    }

    private async Task<bool> storedAsync(RavenLostReplyCommand command)
    {
        using var session = theStore.OpenAsyncSession();
        return await session.LoadAsync<ServerlessRavenDoc>(command.Id, Token) != null;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task the_messages_it_stored_are_sent_once(bool overHttp)
    {
        var command = new RavenLostReplyCommand(Guid.NewGuid().ToString(), true);
        await saveAsync(overHttp, command);
        (await storedAsync(command)).ShouldBeTrue();

        var deadline = DateTimeOffset.UtcNow.Add(20.Seconds());
        while (sent(command) == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100.Milliseconds(), Token);
        }

        sent(command).ShouldBe(1);
        (await SpecAssert.ContinuallyAsync(() => sent(command) == 1, 2.Seconds(), cancellation: Token)).ShouldBeTrue();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task nothing_is_sent_for_a_save_that_really_failed(bool overHttp)
    {
        var command = new RavenLostReplyCommand(Guid.NewGuid().ToString(), false);
        await saveAsync(overHttp, command);

        (await SpecAssert.ContinuallyAsync(() => sent(command) == 0, 3.Seconds(), cancellation: Token)).ShouldBeTrue();
        (await storedAsync(command)).ShouldBeFalse();
    }
}

public record RavenLostReplyCommand(string Id, bool Saved);

public record RavenLostReplyHop(string Id);

public class RavenLostReplyException() : Exception("The session may have been saved, but the reply was lost");

[WolverineIgnore]
public static class RavenLostReplyEndpoint
{
    [WolverinePost("/gh7098/raven")]
    [EmptyResponse]
    public static async Task<RavenLostReplyHop> Post(RavenLostReplyCommand command, IAsyncDocumentSession session,
        CancellationToken token)
    {
        await WriteAsync(command, session, token);
        return new RavenLostReplyHop(command.Id);
    }

    internal static async Task WriteAsync(RavenLostReplyCommand command, IAsyncDocumentSession session,
        CancellationToken token)
    {
        await session.StoreAsync(new ServerlessRavenDoc { Id = command.Id }, token);

        if (command.Saved)
        {
            // Raised once the server has answered that it stored the documents
            session.Advanced.OnAfterSaveChanges += (_, _) => throw new RavenLostReplyException();
        }
        else
        {
            session.Advanced.OnBeforeStore += (_, _) => throw new RavenLostReplyException();
        }
    }
}
