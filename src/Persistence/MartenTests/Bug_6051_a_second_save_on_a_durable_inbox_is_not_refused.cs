using IntegrationTests;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Tracking;

namespace MartenTests;

/// <summary>
/// GH-6051. A handler on a durable inbox that commits its Marten session more than once. The first save marks the
/// inbox row Handled. Every later save used to queue the GH-5423 handled-elsewhere fence with a new keep_until, take
/// that committed mark for another execution's, roll back and discard the envelope: the later writes and every
/// message cascaded after the first save were lost, with nothing dead-lettered. <see cref="save_then_publish_5886" />
/// has the same handler shape but receives on a non-durable queue, where the fence never runs.
/// </summary>
public class Bug_6051_a_second_save_on_a_durable_inbox_is_not_refused : IAsyncLifetime
{
    private const string SchemaName = "bug_6051";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(Bug6051Handlers));

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = SchemaName;
                    })
                    .IntegrateWithWolverine(x => x.MessageStorageSchemaName = SchemaName);

                opts.Policies.UseDurableLocalQueues();
                opts.OnException<Bug6051TransientFailure>().RetryOnce();

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync(Token);

        await theHost.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task a_transactional_handler_that_saves_itself_still_sends_its_cascaded_message()
    {
        var id = Guid.NewGuid();

        var tracked = await theHost.TrackActivity().SendMessageAndWaitAsync(new Bug6051SaveThenCascade(id));

        (await documentExists(id)).ShouldBeTrue();
        tracked.Executed.SingleMessage<Bug6051Cascaded>().Id.ShouldBe(id);
        tracked.Discarded.MessagesOf<Bug6051SaveThenCascade>().ShouldBeEmpty();
    }

    [Fact]
    public async Task a_handler_that_saves_twice_commits_both_saves()
    {
        var message = new Bug6051SaveTwice(Guid.NewGuid(), Guid.NewGuid());

        var tracked = await theHost.TrackActivity().SendMessageAndWaitAsync(message);

        (await documentExists(message.FirstId)).ShouldBeTrue();
        (await documentExists(message.SecondId)).ShouldBeTrue();
        tracked.Discarded.MessagesOf<Bug6051SaveTwice>().ShouldBeEmpty();
    }

    [Fact]
    public async Task an_inline_retry_after_a_committed_save_commits_again()
    {
        var message = new Bug6051SaveThenFailOnce(Guid.NewGuid(), Guid.NewGuid());

        var tracked = await theHost.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(message);

        tracked.AllExceptions().ShouldAllBe(x => x is Bug6051TransientFailure);
        (await documentExists(message.FirstId)).ShouldBeTrue();
        (await documentExists(message.SecondId)).ShouldBeTrue();
        tracked.Discarded.MessagesOf<Bug6051SaveThenFailOnce>().ShouldBeEmpty();
    }

    private async Task<bool> documentExists(Guid id)
    {
        await using var session = theHost.DocumentStore().QuerySession();
        return await session.LoadAsync<Bug6051Doc>(id, Token) != null;
    }
}

public record Bug6051SaveThenCascade(Guid Id);

public record Bug6051SaveTwice(Guid FirstId, Guid SecondId);

public record Bug6051SaveThenFailOnce(Guid FirstId, Guid SecondId);

public record Bug6051Cascaded(Guid Id);

public class Bug6051TransientFailure : Exception;

public class Bug6051Doc
{
    public Guid Id { get; set; }
}

public static class Bug6051Handlers
{
    [Transactional]
    public static async Task<Bug6051Cascaded> Handle(Bug6051SaveThenCascade message, IDocumentSession session)
    {
        session.Store(new Bug6051Doc { Id = message.Id });

        // The handler's own save, then Wolverine's save after the cascaded message is enrolled
        await session.SaveChangesAsync();

        return new Bug6051Cascaded(message.Id);
    }

    public static async Task Handle(Bug6051SaveTwice message, IDocumentSession session)
    {
        session.Store(new Bug6051Doc { Id = message.FirstId });
        await session.SaveChangesAsync();

        session.Store(new Bug6051Doc { Id = message.SecondId });
        await session.SaveChangesAsync();
    }

    public static async Task Handle(Bug6051SaveThenFailOnce message, IDocumentSession session, Envelope envelope)
    {
        session.Store(new Bug6051Doc { Id = message.FirstId });
        await session.SaveChangesAsync();

        // The first attempt's save is committed, so the retry starts from an envelope already marked Handled
        if (envelope.Attempts <= 1) throw new Bug6051TransientFailure();

        session.Store(new Bug6051Doc { Id = message.SecondId });
        await session.SaveChangesAsync();
    }

    public static void Handle(Bug6051Cascaded message)
    {
    }
}
