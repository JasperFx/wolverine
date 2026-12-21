using JasperFx.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using NSubstitute;
using Shouldly;
using Wolverine;
using Wolverine.ComplianceTests;
using Wolverine.CosmosDb;
using Wolverine.CosmosDb.Internals;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.Durability;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace CosmosDbTests;

/// <summary>
/// GH-6826. CosmosDB has no transaction around a handler, so a process that died in the middle of one left behind
/// whatever Wolverine had already written for it. The Eager check created the Handled record before the handler ran,
/// so every redelivery of that message was refused and the message was lost; and the outbox and scheduled documents
/// were written as the handler published them, so recovery sent messages for a handler that never finished. The outbox
/// is now written at the commit, and the Eager check is a claim on a lease that becomes the Handled record at the
/// commit. Each "attempt" here is a message context and an envelope transaction, the way the generated handler uses
/// them, and a process that dies is one that is simply abandoned: never committed and never rolled back.
/// </summary>
[Collection("cosmosdb")]
public class eager_idempotency_claims_on_a_lease_6826 : IAsyncLifetime
{
    private readonly AppFixture _fixture;
    private IHost theHost = null!;
    private readonly SettableClock theClock = new();
    private readonly DurabilitySettings theSettings = new() { IdempotencyLease = 2.Minutes() };

    public eager_idempotency_claims_on_a_lease_6826(AppFixture fixture)
    {
        _fixture = fixture;
        theSettings.Clock = theClock;
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _fixture.ClearAll();

        theHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();

                opts.Services.AddSingleton(_fixture.Client);
                opts.UseCosmosDbPersistence(AppFixture.DatabaseName);

                opts.PublishMessage<LeasePublished>().To("stub://lease-6826").UseDurableOutbox();
                opts.LocalQueueFor<LeaseScheduled>().UseDurableInbox();
            }).StartAsync(Token);
    }

    public async ValueTask DisposeAsync()
    {
        await theHost.StopAsync();
        theHost.Dispose();
    }

    private (MessageContext Context, CosmosDbEnvelopeTransaction Transaction) startAttempt(Envelope delivery)
    {
        var context = new MessageContext(theHost.GetRuntime());
        context.ReadEnvelope(delivery, Substitute.For<IChannelCallback>());
        var transaction = new CosmosDbEnvelopeTransaction(_fixture.Container, context);
        context.EnlistInOutbox(transaction);
        return (context, transaction);
    }

    // Another delivery of the same message: the same id at the same destination
    private static Envelope redeliveryOf(Envelope original)
    {
        var copy = ObjectMother.Envelope();
        copy.Id = original.Id;
        copy.Destination = original.Destination;
        return copy;
    }

    private Task<PersistedCountsSnapshot> countsAsync() => PersistedCountsSnapshot.ReadAsync(theHost);

    [Fact]
    public async Task a_process_that_dies_mid_handler_leaves_nothing_to_send_and_the_redelivery_runs()
    {
        var message = ObjectMother.Envelope();

        var (context, transaction) = startAttempt(message);
        (await transaction.TryMakeEagerIdempotencyCheckAsync(message, theSettings, Token)).ShouldBeTrue();
        await context.PublishAsync(new LeasePublished(message.Id));
        await context.ScheduleAsync(new LeaseScheduled(message.Id), 1.Hours());

        // The process dies here: no commit, no rollback

        var counts = await countsAsync();
        counts.Outgoing.ShouldBe(0, "Recovery would send a message for a handler that never finished");
        counts.Scheduled.ShouldBe(0, "The scheduler would run a message for a handler that never finished");
        counts.Handled.ShouldBe(0, "The redelivery would be refused, and the message lost");

        // The broker redelivers it once the dead process's lease has run out
        theClock.Advance(theSettings.IdempotencyLease + 1.Seconds());
        var redelivery = redeliveryOf(message);
        var (context2, transaction2) = startAttempt(redelivery);
        (await transaction2.TryMakeEagerIdempotencyCheckAsync(redelivery, theSettings, Token))
            .ShouldBeTrue("The redelivery must run the handler");
        await context2.PublishAsync(new LeasePublished(message.Id));
        await transaction2.CommitAsync(Token);

        counts = await countsAsync();
        counts.Outgoing.ShouldBe(1);
        counts.Handled.ShouldBe(1);
    }

    [Fact]
    public async Task a_redelivery_inside_the_lease_is_retried_after_it_and_then_handled()
    {
        var message = ObjectMother.Envelope();
        var (_, transaction) = startAttempt(message);
        (await transaction.TryMakeEagerIdempotencyCheckAsync(message, theSettings, Token)).ShouldBeTrue();

        // The first attempt's process died. A redelivery a minute later is inside its lease
        theClock.Advance(1.Minutes());
        var early = redeliveryOf(message);
        var (_, earlyTransaction) = startAttempt(early);
        var held = await Should.ThrowAsync<IdempotencyLeaseHeldException>(() =>
            earlyTransaction.TryMakeEagerIdempotencyCheckAsync(early, theSettings, Token));

        // Retried once the lease ends, not discarded as a duplicate or dead-lettered
        var continuation = theHost.GetRuntime().Options.HandlerGraph.Failures
            .DetermineExecutionContinuation(held, early);
        var retry = continuation.ShouldBeOfType<ScheduledRetryContinuation>();
        retry.Delay.ShouldBeGreaterThan(1.Minutes() - 1.Seconds());
        retry.Delay.ShouldBeLessThan(theSettings.IdempotencyLease);

        // The retry, after the lease, takes the claim over and handles the message
        theClock.Advance(retry.Delay);
        var later = redeliveryOf(message);
        var (_, laterTransaction) = startAttempt(later);
        (await laterTransaction.TryMakeEagerIdempotencyCheckAsync(later, theSettings, Token)).ShouldBeTrue();
        await laterTransaction.CommitAsync(Token);

        (await countsAsync()).Handled.ShouldBe(1);

        // And a copy after that is the duplicate
        var duplicate = redeliveryOf(message);
        var (_, duplicateTransaction) = startAttempt(duplicate);
        (await duplicateTransaction.TryMakeEagerIdempotencyCheckAsync(duplicate, theSettings, Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task a_concurrent_copy_is_held_off_until_the_first_commits_and_is_then_a_duplicate()
    {
        var message = ObjectMother.Envelope();
        var (_, first) = startAttempt(message);
        (await first.TryMakeEagerIdempotencyCheckAsync(message, theSettings, Token)).ShouldBeTrue();

        var copy = redeliveryOf(message);
        var (_, second) = startAttempt(copy);
        await Should.ThrowAsync<IdempotencyLeaseHeldException>(() =>
            second.TryMakeEagerIdempotencyCheckAsync(copy, theSettings, Token));

        await first.CommitAsync(Token);

        var after = redeliveryOf(message);
        var (_, third) = startAttempt(after);
        (await third.TryMakeEagerIdempotencyCheckAsync(after, theSettings, Token)).ShouldBeFalse();
    }

    [Fact]
    public async Task a_failed_attempt_gives_its_claim_back()
    {
        var message = ObjectMother.Envelope();
        var (_, transaction) = startAttempt(message);
        (await transaction.TryMakeEagerIdempotencyCheckAsync(message, theSettings, Token)).ShouldBeTrue();

        await transaction.RollbackAsync();

        // The retry, at once, is neither held off nor refused
        var retry = redeliveryOf(message);
        var (_, retryTransaction) = startAttempt(retry);
        (await retryTransaction.TryMakeEagerIdempotencyCheckAsync(retry, theSettings, Token)).ShouldBeTrue();
    }
}

public record LeasePublished(Guid Id);

public record LeaseScheduled(Guid Id);

internal class SettableClock : TimeProvider
{
    private DateTimeOffset _now = DateTimeOffset.UtcNow;

    public override DateTimeOffset GetUtcNow() => _now;

    public void Advance(TimeSpan time) => _now = _now.Add(time);
}

internal record PersistedCountsSnapshot(int Outgoing, int Scheduled, int Handled)
{
    public static async Task<PersistedCountsSnapshot> ReadAsync(IHost host)
    {
        var counts = await host.GetRuntime().Storage.Admin.FetchCountsAsync();
        return new PersistedCountsSnapshot(counts.Outgoing, counts.Scheduled, counts.Handled);
    }
}
