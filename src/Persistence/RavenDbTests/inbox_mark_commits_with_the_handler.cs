using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Raven.Client.Documents;
using Raven.Client.Documents.Session;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.RavenDb;
using Wolverine.Runtime;
using Wolverine.Runtime.Handlers;
using Wolverine.Tracking;

namespace RavenDbTests;

/// <summary>
/// GH-RAVEN-MARK. On PostgreSQL the incoming envelope is marked Handled in the same transaction as the handler's own work.
/// On RavenDB the handler's session was saved first and the envelope marked in a separate request afterwards, so a
/// process that died between the two left the work committed and the envelope Incoming, and recovery ran the handler
/// a second time. The mark now rides the handler's own <c>SaveChangesAsync()</c>.
/// </summary>
[Collection("raven")]
public class inbox_mark_commits_with_the_handler : IAsyncLifetime
{
    private readonly DatabaseFixture _fixture;
    private IDocumentStore theStore = null!;
    private IHost theHost = null!;

    public inbox_mark_commits_with_the_handler(DatabaseFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        RavenInboxMarkHandler.HandledWhenCommitted = null;
        theStore = _fixture.StartRavenStore();

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RavenInboxMarkHandler));

                opts.Services.AddSingleton(theStore);
                opts.UseRavenDbPersistence();
                opts.Policies.AutoApplyTransactions();

                opts.LocalQueueFor<RavenInboxMarked>().UseDurableInbox();
            }).StartAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
        theStore.Dispose();
    }

    [Fact]
    public async Task the_envelope_is_handled_as_soon_as_the_handler_work_is_committed()
    {
        var message = new RavenInboxMarked(Guid.NewGuid().ToString());
        await theHost.SendMessageAndWaitAsync(message);

        using (var session = theStore.OpenAsyncSession())
        {
            (await session.LoadAsync<RavenInboxMarkDoc>(message.Id, Token)).ShouldNotBeNull();
        }

        // Read in AfterCommit, before DurableReceiver's own mark could have run. On PostgreSQL this is true
        RavenInboxMarkHandler.HandledWhenCommitted.ShouldBe(true,
            "The handler's work was committed while its envelope was still Incoming");
    }

    [Fact]
    public void a_saga_queues_the_mark_ahead_of_its_commit()
    {
        var code = generateSagaCode();

        var mark = code.IndexOf("QueueInboxMark(", StringComparison.Ordinal);
        var commit = code.IndexOf(".SaveChangesAsync(", StringComparison.Ordinal);

        mark.ShouldBeGreaterThan(-1, "The saga's commit does not mark its envelope Handled");
        commit.ShouldBeGreaterThan(mark);
    }

    private string generateSagaCode()
    {
        // Built without starting it, as after_commit_runs_after_the_commit does, so only the chain is compiled
        using var host = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Services.AddSingleton(theStore);
                opts.UseRavenDbPersistence();
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(RavenInboxMarkSaga));
            })
            .Build();

        _ = host.Services.GetServices<ICodeFileCollection>().ToArray();

        var handlerGraph = host.Services.GetRequiredService<HandlerGraph>();
        var generatedAssembly = handlerGraph.StartAssembly(handlerGraph.Rules);
        var chain = handlerGraph.ChainFor(typeof(ContinueRavenInboxMarkSaga));
        chain.ShouldNotBeNull();

        ((ICodeFile)chain).AssembleTypes(generatedAssembly);
        return generatedAssembly.GenerateCode(host.Services.GetService<IServiceVariableSource>());
    }
}

public record RavenInboxMarked(string Id);

public class RavenInboxMarkDoc
{
    public string Id { get; set; } = null!;
}

[WolverineIgnore]
public static class RavenInboxMarkHandler
{
    public static bool? HandledWhenCommitted;

    public static Task Handle(RavenInboxMarked message, IAsyncDocumentSession session)
    {
        return session.StoreAsync(new RavenInboxMarkDoc { Id = message.Id });
    }

    public static async Task AfterCommit(Envelope envelope, IWolverineRuntime runtime)
    {
        HandledWhenCommitted = await runtime.Storage.Inbox.IsHandledAsync(envelope, CancellationToken.None);
    }
}

public record StartRavenInboxMarkSaga(string Id);

public record ContinueRavenInboxMarkSaga(string Id);

[WolverineIgnore]
public class RavenInboxMarkSaga : Saga
{
    public string Id { get; set; } = null!;
    public int Count { get; set; }

    public static RavenInboxMarkSaga Start(StartRavenInboxMarkSaga message) => new() { Id = message.Id };

    public void Handle(ContinueRavenInboxMarkSaga message) => Count++;
}
