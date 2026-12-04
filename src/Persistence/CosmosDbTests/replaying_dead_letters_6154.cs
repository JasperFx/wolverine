using System.Collections.Concurrent;
using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.CosmosDb;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability.DeadLetterManagement;
using Wolverine.Tracking;

namespace CosmosDbTests;

/// <summary>
/// GH-6154. <c>ReplayMatchingAsync</c> and <c>EditAndReplayAsync</c> mark a dead letter replayable, but nothing in
/// Wolverine.CosmosDb moved a replayable dead letter back into the inbox, so a replay never ran the message. The
/// durability agent now does, as the relational stores' agent and RavenDB's replayer do
/// </summary>
[Collection("cosmosdb")]
public class replaying_dead_letters_6154
{
    private readonly AppFixture _fixture;

    public replaying_dead_letters_6154(AppFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task a_replayable_dead_letter_is_moved_back_into_the_inbox()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var ct = TestContext.Current.CancellationToken;

        var replayed = ObjectMother.Envelope();
        replayed.Attempts = 3;
        await store.Inbox.StoreIncomingAsync(replayed);
        await store.Inbox.MoveToDeadLetterStorageAsync(replayed, new DivideByZeroException("Kaboom!"));

        var leftAlone = ObjectMother.Envelope();
        await store.Inbox.StoreIncomingAsync(leftAlone);
        await store.Inbox.MoveToDeadLetterStorageAsync(leftAlone, new DivideByZeroException("Kaboom!"));

        await store.DeadLetters.ReplayMatchingAsync(new DeadLetterEnvelopeQuery([replayed.Id]), ct);

        (await store.MoveReplayableDeadLettersToIncomingAsync(NullLogger.Instance, ct)).ShouldBe(1);

        var incoming = (await store.Admin.AllIncomingAsync()).ShouldHaveSingleItem();
        incoming.Id.ShouldBe(replayed.Id);
        incoming.Status.ShouldBe(EnvelopeStatus.Incoming);
        incoming.OwnerId.ShouldBe(0);
        incoming.Attempts.ShouldBe(0);
        incoming.Destination.ShouldBe(replayed.Destination);

        (await store.DeadLetters.DeadLetterEnvelopeByIdAsync(replayed.Id)).ShouldBeNull();
        (await store.DeadLetters.DeadLetterEnvelopeByIdAsync(leftAlone.Id)).ShouldNotBeNull()
            .Replayable.ShouldBeFalse();

        // Nothing left to move
        (await store.MoveReplayableDeadLettersToIncomingAsync(NullLogger.Instance, ct)).ShouldBe(0);
    }

    [Fact]
    public async Task an_edited_dead_letter_is_replayed_with_its_new_body()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var ct = TestContext.Current.CancellationToken;

        var envelope = ObjectMother.Envelope();
        await store.Inbox.StoreIncomingAsync(envelope);
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Kaboom!"));

        await store.DeadLetters.EditAndReplayAsync(envelope.Id, [7, 7, 7], ct);

        (await store.MoveReplayableDeadLettersToIncomingAsync(NullLogger.Instance, ct)).ShouldBe(1);

        (await store.Admin.AllIncomingAsync()).ShouldHaveSingleItem().Data.ShouldBe(new byte[] { 7, 7, 7 });
    }

    [Fact]
    public async Task an_archived_dead_letter_is_not_replayed()
    {
        await _fixture.ClearAll();
        var store = _fixture.BuildMessageStore();
        var ct = TestContext.Current.CancellationToken;

        var envelope = ObjectMother.Envelope();
        await store.Inbox.StoreIncomingAsync(envelope);
        await store.Inbox.MoveToDeadLetterStorageAsync(envelope, new DivideByZeroException("Kaboom!"));
        await store.DeadLetters.ReplayMatchingAsync(new DeadLetterEnvelopeQuery([envelope.Id]), ct);
        await store.DeadLetters.ArchiveMatchingAsync(new DeadLetterEnvelopeQuery([envelope.Id]), ct);

        (await store.MoveReplayableDeadLettersToIncomingAsync(NullLogger.Instance, ct)).ShouldBe(0);
        (await store.Admin.AllIncomingAsync()).ShouldBeEmpty();
    }

    [Fact]
    public async Task replaying_a_dead_letter_runs_the_message_again()
    {
        await _fixture.ClearAll();
        var ct = TestContext.Current.CancellationToken;
        ReplayedMessageHandler.Reset();

        using var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.ScheduledJobFirstExecution = 0.Seconds();
                opts.Durability.ScheduledJobPollingTime = 1.Seconds();
                opts.UseCosmosDbPersistence(AppFixture.DatabaseName);
                opts.Services.AddSingleton(_fixture.Client);
                opts.ServiceName = "dlq-replay";

                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(ReplayedMessageHandler));
                opts.LocalQueueFor<ReplayedMessage>().UseDurableInbox();
                opts.OnException<ReplayedMessageFailure>().MoveToErrorQueue();
            }).StartAsync(ct);

        var message = new ReplayedMessage(Guid.NewGuid());

        // The first attempt fails and the message is dead lettered
        await host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .PublishMessageAndWaitAsync(message);

        var store = host.GetRuntime().Storage;
        var deadLetters = await store.DeadLetters.QueryAsync(new DeadLetterEnvelopeQuery(TimeRange.AllTime()), ct);
        var deadLetter = deadLetters.Envelopes.ShouldHaveSingleItem();
        ReplayedMessageHandler.Handled.ShouldBeEmpty();

        await store.DeadLetters.ReplayMatchingAsync(new DeadLetterEnvelopeQuery([deadLetter.Id]), ct);

        // The durability agent moves it back into the inbox and recovers it, and this time it succeeds
        var deadline = DateTimeOffset.UtcNow.AddSeconds(60);
        while (DateTimeOffset.UtcNow < deadline && !ReplayedMessageHandler.Handled.Contains(message.Id))
        {
            await Task.Delay(250.Milliseconds(), ct);
        }

        ReplayedMessageHandler.Handled.ShouldContain(message.Id);
        (await store.DeadLetters.DeadLetterEnvelopeByIdAsync(deadLetter.Id)).ShouldBeNull();

        await host.StopAsync(ct);
    }
}

public record ReplayedMessage(Guid Id);

public class ReplayedMessageFailure : Exception;

public static class ReplayedMessageHandler
{
    private static readonly ConcurrentDictionary<Guid, int> _attempts = new();
    public static readonly ConcurrentBag<Guid> Handled = new();

    public static void Reset()
    {
        _attempts.Clear();
        Handled.Clear();
    }

    public static void Handle(ReplayedMessage message)
    {
        // Fails the first time it is handled, then succeeds
        if (_attempts.AddOrUpdate(message.Id, 1, (_, count) => count + 1) == 1)
        {
            throw new ReplayedMessageFailure();
        }

        Handled.Add(message.Id);
    }
}
