using System.Collections.Concurrent;
using IntegrationTests;
using Bobcat;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Marten.Services;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Storage;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Persistence.Durability;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace MartenTests.Bugs;

/// <summary>
/// GH-7091. A handler's Marten transaction can COMMIT on the server and still fail on the client, when the connection
/// drops before the reply arrives. The work was applied once and the inbox said so, but the messages the handler
/// cascaded had been stored by that commit under this live node's ownership, and discarded from its memory with the
/// failed attempt. Nothing recovers a live node's rows before the stale outbox sweep, an hour later by default.
/// </summary>
public class Bug_7091_outgoing_messages_of_a_commit_that_reported_an_error : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        AmbiguousMartenCommitHandler.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobPollingTime = 500.Milliseconds();

                opts.Services.AddMarten(m =>
                    {
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "gh7091";
                        m.DisableNpgsqlLogging = true;
                    })
                    .UseLightweightSessions()
                    .IntegrateWithWolverine(x => x.MessageStorageSchemaName = "gh7091");

                opts.Policies.AutoApplyTransactions();
                opts.Policies.UseDurableLocalQueues();
                opts.Policies.UseDurableOutboxOnAllSendingEndpoints();
                opts.Policies.UseDurableInboxOnAllListeners();

                opts.PublishMessage<AmbiguousHop>().ToPostgresqlQueue("gh7091");
                opts.ListenToPostgresqlQueue("gh7091");

                opts.OnException<LostCommitReplyException>().MoveToErrorQueue();
                opts.OnException<LostCommitReplyRetriedException>().RetryTimes(2).Then.MoveToErrorQueue();

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(AmbiguousMartenCommitHandler));
                opts.Services.AddResourceSetupOnStartup(StartupAction.ResetState);
            }).StartAsync(TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync(TestContext.Current.CancellationToken);
        _host.Dispose();
    }

    [Theory]
    [InlineData(CommitOutcome.AppliedThenFailed)]
    // The retry finds the message already handled and commits nothing
    [InlineData(CommitOutcome.AppliedThenFailedAndRetried)]
    public async Task the_cascaded_messages_are_delivered_once(CommitOutcome outcome)
    {
        var command = new AmbiguousMartenCommit(Guid.NewGuid(), outcome);
        await _host.MessageBus().PublishAsync(command);

        await assertDeliveredOnceAsync(command);
        await assertStoredOnceAsync(command);
    }

    [Fact]
    public async Task the_cascaded_messages_of_an_inline_invocation_are_delivered_once()
    {
        var command = new AmbiguousMartenCommit(Guid.NewGuid(), CommitOutcome.AppliedThenFailed);

        // No inbox row says that this one was handled
        await Should.ThrowAsync<Exception>(() =>
            _host.InvokeMessageAndWaitAsync(command, timeoutInMilliseconds: 30000));

        await assertDeliveredOnceAsync(command);
        await assertStoredOnceAsync(command);
    }

    [Fact]
    public async Task nothing_is_sent_for_a_commit_that_really_failed()
    {
        var command = new AmbiguousMartenCommit(Guid.NewGuid(), CommitOutcome.RolledBack);
        await _host.MessageBus().PublishAsync(command);

        await waitForAsync(() => AmbiguousMartenCommitHandler.Executions.Contains(command.Id));

        (await SpecAssert.ContinuallyAsync(() => AmbiguousMartenCommitHandler.Received.IsEmpty, 3.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue();

        (await _host.GetRuntime().Storage.Admin.FetchCountsAsync()).Outgoing.ShouldBe(0);
    }

    private static async Task assertDeliveredOnceAsync(AmbiguousMartenCommit command)
    {
        // Two to a PostgreSQL queue, one to the same queue later, and one to a durable local queue
        string[] expected = ["hop 1", "hop 2", "later hop", "local"];

        await waitForAsync(() => receivedFor(command).Length >= expected.Length);
        receivedFor(command).ShouldBe(expected);

        // And not a second time by a later recovery
        (await SpecAssert.ContinuallyAsync(() => receivedFor(command).Length == expected.Length, 2.Seconds(),
            cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue();
    }

    private async Task assertStoredOnceAsync(AmbiguousMartenCommit command)
    {
        await using var session = _host.DocumentStore().QuerySession();
        (await session.LoadAsync<AmbiguousCommitDocument>(command.Id, TestContext.Current.CancellationToken))
            .ShouldNotBeNull();

        var storage = _host.GetRuntime().Storage;
        await waitForAsync(async () => (await storage.Admin.FetchCountsAsync()).Outgoing == 0);
        (await storage.Admin.FetchCountsAsync()).Outgoing.ShouldBe(0);
    }

    private static string[] receivedFor(AmbiguousMartenCommit command)
    {
        return AmbiguousMartenCommitHandler.Received.Where(x => x.Id == command.Id).Select(x => x.Name).Order()
            .ToArray();
    }

    private static Task waitForAsync(Func<bool> condition) => waitForAsync(() => Task.FromResult(condition()));

    private static async Task waitForAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTimeOffset.UtcNow.Add(20.Seconds());
        while (!await condition() && DateTimeOffset.UtcNow < deadline)
        {
            await Task.Delay(100.Milliseconds(), TestContext.Current.CancellationToken);
        }
    }
}

public enum CommitOutcome
{
    AppliedThenFailed,
    AppliedThenFailedAndRetried,
    RolledBack
}

public record AmbiguousMartenCommit(Guid Id, CommitOutcome Outcome);

public record AmbiguousHop(Guid Id, string Name);

public record AmbiguousLocalHop(Guid Id, string Name);

public class AmbiguousCommitDocument
{
    public Guid Id { get; set; }
}

public class LostCommitReplyException() : Exception("The commit applied, but its reply was lost");

public class LostCommitReplyRetriedException() : Exception("The commit applied, but its reply was lost. Try again");

/// <summary>
/// Fails the first commit of a message, either before the COMMIT is sent or straight after it applied. Marten runs
/// AfterCommitAsync ahead of every session listener, so ahead of Wolverine's flush of the outgoing messages
/// </summary>
public class FailsTheCommit(CommitOutcome outcome) : ITransactionParticipant
{
    public Task BeforeCommitAsync(NpgsqlConnection connection, NpgsqlTransaction transaction, CancellationToken token)
    {
        if (outcome == CommitOutcome.RolledBack) throw new LostCommitReplyException();
        return Task.CompletedTask;
    }

    public Task AfterCommitAsync(CancellationToken token)
    {
        throw outcome == CommitOutcome.AppliedThenFailedAndRetried
            ? new LostCommitReplyRetriedException()
            : new LostCommitReplyException();
    }
}

public static class AmbiguousMartenCommitHandler
{
    public static readonly ConcurrentBag<Guid> Executions = new();
    public static readonly ConcurrentBag<(Guid Id, string Name)> Received = new();

    public static void Reset()
    {
        Executions.Clear();
        Received.Clear();
    }

    public static OutgoingMessages Handle(AmbiguousMartenCommit message, IDocumentSession session)
    {
        if (!Executions.Contains(message.Id))
        {
            ((ITransactionParticipantRegistrar)session).AddTransactionParticipant(new FailsTheCommit(message.Outcome));
        }

        Executions.Add(message.Id);
        session.Store(new AmbiguousCommitDocument { Id = message.Id });

        var messages = new OutgoingMessages
        {
            new AmbiguousHop(message.Id, "hop 1"),
            new AmbiguousHop(message.Id, "hop 2"),
            new AmbiguousLocalHop(message.Id, "local")
        };
        messages.Delay(new AmbiguousHop(message.Id, "later hop"), 1.Seconds());

        return messages;
    }

    public static void Handle(AmbiguousHop message) => Received.Add((message.Id, message.Name));

    public static void Handle(AmbiguousLocalHop message) => Received.Add((message.Id, message.Name));
}
