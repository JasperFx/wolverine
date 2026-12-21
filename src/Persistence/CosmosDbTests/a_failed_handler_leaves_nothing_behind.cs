using JasperFx.Core;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.CosmosDb;
using Wolverine.ErrorHandling;
using Wolverine.Persistence;
using Wolverine.Persistence.Durability;
using Wolverine.Tracking;

namespace CosmosDbTests;

/// <summary>
/// GH-COSMOS-ROLLBACK. Cosmos DB has no transaction that spans the handler's own writes and Wolverine's documents, so each
/// document is written as soon as Wolverine has it. On PostgreSQL a handler that fails takes everything it wrote back
/// out with its transaction. On Cosmos DB the documents stayed: the Handled document of an <c>Eager</c> idempotency
/// check made the retry of the same message a duplicate of itself, and the outbox and scheduled documents of a handler
/// that never finished were later sent by recovery. The envelope transaction now deletes them when the attempt fails.
/// </summary>
[Collection("cosmosdb")]
public class a_failed_handler_leaves_nothing_behind : IAsyncLifetime
{
    private readonly AppFixture _fixture;
    private IHost theHost = null!;

    public a_failed_handler_leaves_nothing_behind(AppFixture fixture)
    {
        _fixture = fixture;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.ClearAll();
        CosmosFailsOnceHandler.Attempts = 0;
        CosmosFailsOnceHandler.Succeeded = 0;

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(CosmosFailsOnceHandler))
                    .IncludeType(typeof(CosmosFailsAfterPublishingHandler));

                opts.Services.AddSingleton(_fixture.Client);
                opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
                opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager);

                opts.OnException<CosmosFirstAttemptFailure>().RetryOnce();
                opts.OnException<CosmosAlwaysFails>().MoveToErrorQueue();

                opts.PublishMessage<CosmosPublishedByAFailure>().To("stub://cosmos-failed-handler").UseDurableOutbox();
                opts.LocalQueueFor<CosmosScheduledByAFailure>().UseDurableInbox();
            }).StartAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    [Fact]
    public async Task an_eager_transactional_handler_records_the_message_as_handled()
    {
        // GH-COSMOS-EAGER: the Cosmos DB transactional middleware never emitted the Eager check at all, so
        // AutoApplyTransactions(IdempotencyStyle.Eager) and [Transactional(IdempotencyStyle.Eager)] did nothing
        await theHost.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new CosmosFailsOnce(Guid.NewGuid()));

        var counts = await theHost.GetRuntime().Storage.Admin.FetchCountsAsync();
        counts.Handled.ShouldBe(1, "No Eager idempotency check ran, so a redelivery of this message would run again");
    }

    [Fact]
    public async Task the_retry_of_a_failed_attempt_is_not_refused_as_a_duplicate()
    {
        await theHost.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new CosmosFailsOnce(Guid.NewGuid()));

        CosmosFailsOnceHandler.Attempts.ShouldBe(2);
        CosmosFailsOnceHandler.Succeeded.ShouldBe(1,
            "The failed attempt's Handled document made its own retry a duplicate, so the message was never handled");
    }

    [Fact]
    public async Task the_outbox_and_scheduled_documents_of_a_failed_attempt_are_removed()
    {
        await theHost.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new CosmosFailsAfterPublishing(Guid.NewGuid()));

        var counts = await theHost.GetRuntime().Storage.Admin.FetchCountsAsync();
        counts.Outgoing.ShouldBe(0, "Recovery would send a message from a handler that failed");
        counts.Scheduled.ShouldBe(0, "Recovery would run a message scheduled by a handler that failed");
        counts.Handled.ShouldBe(0, "A redelivery would be refused as a duplicate of a message that was never handled");
    }
}

public record CosmosFailsOnce(Guid Id);

public record CosmosFailsAfterPublishing(Guid Id);

public record CosmosPublishedByAFailure(Guid Id);

public record CosmosScheduledByAFailure(Guid Id);

public class CosmosFirstAttemptFailure : Exception;

public class CosmosAlwaysFails : Exception;

[WolverineIgnore]
public static class CosmosFailsOnceHandler
{
    public static int Attempts;
    public static int Succeeded;

    // Takes the Container, so the Cosmos DB transactional middleware and its Eager check apply
    public static void Handle(CosmosFailsOnce message, Container container)
    {
        if (Interlocked.Increment(ref Attempts) == 1) throw new CosmosFirstAttemptFailure();
        Interlocked.Increment(ref Succeeded);
    }
}

[WolverineIgnore]
public static class CosmosFailsAfterPublishingHandler
{
    public static async Task Handle(CosmosFailsAfterPublishing message, Container container, IMessageContext bus)
    {
        await bus.PublishAsync(new CosmosPublishedByAFailure(message.Id));
        await bus.ScheduleAsync(new CosmosScheduledByAFailure(message.Id), 1.Hours());
        throw new CosmosAlwaysFails();
    }
}
