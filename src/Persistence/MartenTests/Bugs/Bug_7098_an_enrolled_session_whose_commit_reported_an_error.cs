using System.Collections.Concurrent;
using IntegrationTests;
using Bobcat;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Marten.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Weasel.Storage;
using Wolverine;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace MartenTests.Bugs;

/// <summary>
/// GH-7098. The application commits a session it enrolled in <see cref="IMartenOutbox" /> itself, so Wolverine does not see
/// that commit fail. When it went through all the same, its outgoing messages wait for
/// <see cref="DurabilitySettings.OutboxStaleTime" />. This holds what the documentation says about it: they are late, but
/// they are delivered, once.
/// </summary>
public class Bug_7098_an_enrolled_session_whose_commit_reported_an_error : IAsyncLifetime
{
    private const string Schema = "gh7098";
    private static readonly TimeSpan theStaleTime = 8.Seconds();

    private IHost theHost = null!;

    public async ValueTask InitializeAsync()
    {
        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();
                opts.Durability.OutboxStaleTime = theStaleTime;

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = Schema;
                        m.DisableNpgsqlLogging = true;
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine(x => x.MessageStorageSchemaName = Schema);

                opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
                opts.Policies.UseDurableInboxOnAllListeners();

                opts.PublishMessage<EnrolledSessionHop>().ToPostgresqlQueue(Schema);
                opts.ListenToPostgresqlQueue(Schema);

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(EnrolledSessionHopHandler));
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync(TestContext.Current.CancellationToken);
        theHost.Dispose();
    }

    private async Task<Guid> saveAnEnrolledSessionAsync(CommitOutcome outcome)
    {
        var id = Guid.NewGuid();

        await using var scope = theHost.Services.CreateAsyncScope();
        var outbox = scope.ServiceProvider.GetRequiredService<IMartenOutbox>();
        var session = scope.ServiceProvider.GetRequiredService<IDocumentSession>();
        outbox.Enroll(session);

        session.Store(new AmbiguousCommitDocument { Id = id });
        ((ITransactionParticipantRegistrar)session).AddTransactionParticipant(new FailsTheCommit(outcome));
        await outbox.PublishAsync(new EnrolledSessionHop(id));

        await Should.ThrowAsync<LostCommitReplyException>(() =>
            session.SaveChangesAsync(TestContext.Current.CancellationToken));

        return id;
    }

    private static int receivedFor(Guid id) => EnrolledSessionHopHandler.Received.Count(x => x == id);

    [Fact]
    public async Task its_messages_wait_for_the_stale_outbox_time_and_are_delivered_once()
    {
        var id = await saveAnEnrolledSessionAsync(CommitOutcome.AppliedThenFailed);

        // Longer than the checks for the messages of a failed handler take to find them
        (await SpecAssert.ContinuallyAsync(() => receivedFor(id) == 0, 4.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue();
        (await theHost.GetRuntime().Storage.Admin.FetchCountsAsync()).Outgoing.ShouldBe(1);

        var deadline = DateTimeOffset.UtcNow.Add(30.Seconds());
        while (receivedFor(id) == 0 && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }

        receivedFor(id).ShouldBe(1);
        (await SpecAssert.ContinuallyAsync(() => receivedFor(id) == 1, 2.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    [Fact]
    public async Task nothing_is_sent_for_a_commit_that_really_failed()
    {
        var id = await saveAnEnrolledSessionAsync(CommitOutcome.RolledBack);

        (await SpecAssert.ContinuallyAsync(() => receivedFor(id) == 0, theStaleTime + 3.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue();
        (await theHost.GetRuntime().Storage.Admin.FetchCountsAsync()).Outgoing.ShouldBe(0);
    }
}

public record EnrolledSessionHop(Guid Id);

public static class EnrolledSessionHopHandler
{
    public static readonly ConcurrentBag<Guid> Received = new();

    public static void Handle(EnrolledSessionHop message) => Received.Add(message.Id);
}
