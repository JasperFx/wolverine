using IntegrationTests;
using JasperFx;
using JasperFx.Events.Projections;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Persistence;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace MartenTests;

/// <summary>
/// R2 (durable compliance rig). Eager idempotency on a buffered or inline endpoint used to commit a Handled inbox row
/// with its own <c>SaveChangesAsync</c> BEFORE the handler ran. When the handler then failed and the broker gave the
/// message back, the redelivery hit that row's primary key and was thrown away as a duplicate of itself -- a message
/// that was never handled. The handled row now goes into the handler's own session, so it commits or rolls back with
/// the work it records.
/// </summary>
public class eager_idempotency_rides_the_marten_transaction : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        FailsTheFirstTimeHandler.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType(typeof(FailsTheFirstTimeHandler))
                    .IncludeType(typeof(SavesNothingHandler)).IncludeType(typeof(EagerWriteHandler));
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Policies.AutoApplyTransactions(IdempotencyStyle.Eager);

                // What a broker's requeue looks like from here: this attempt is over, and a fresh delivery of the
                // same message comes later
                opts.OnException<FirstAttemptFailure>().Discard();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "idempotent_rides_tx";
                    m.Schema.For<EagerAccount>().UseOptimisticConcurrency(true);
                    m.Projections.Snapshot<EagerTally>(SnapshotLifecycle.Inline);
                }).IntegrateWithWolverine();
            }).StartAsync(TestContext.Current.CancellationToken);

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task a_redelivery_after_a_failed_attempt_is_handled_and_then_deduplicated()
    {
        var id = Guid.NewGuid();
        var tracked = await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new FailsTheFirstTime(id));

        var envelope = tracked.Discarded.SingleEnvelope<FailsTheFirstTime>();
        var circuit = _host.GetRuntime().Endpoints.FindListenerCircuit(envelope.Destination!)!;

        // The broker delivers it again: a new envelope, as far as the inbox knows
        var redelivered = await redeliverAsync(circuit, envelope);
        redelivered.Discarded.Envelopes().ShouldBeEmpty();

        await using (var session = _host.DocumentStore().QuerySession())
        {
            (await session.LoadAsync<HandledOnce>(id, TestContext.Current.CancellationToken)).ShouldNotBeNull();
        }

        // ...and once it HAS been handled, a further delivery really is a duplicate
        var duplicate = await redeliverAsync(circuit, envelope);
        duplicate.Discarded.SingleEnvelope<FailsTheFirstTime>().ShouldNotBeNull();
        FailsTheFirstTimeHandler.Handled(id).ShouldBe(1);
    }

    [Fact]
    public async Task a_handler_that_saves_nothing_still_leaves_a_record_of_completion()
    {
        // The check opens the session's transaction; it has to commit even when the handler gave it nothing else
        var tracked = await _host.SendMessageAndWaitAsync(new SavesNothing(Guid.NewGuid()));
        var envelope = tracked.Executed.SingleEnvelope<SavesNothing>();
        var circuit = _host.GetRuntime().Endpoints.FindListenerCircuit(envelope.Destination!)!;

        var duplicate = await redeliverAsync(circuit, envelope);
        duplicate.Discarded.SingleEnvelope<SavesNothing>().ShouldNotBeNull();
    }

    // The check queues a statement of its own so that a handler with nothing to save still commits. That statement
    // returned a row Marten was told it would not, so every answer after it was read one place off: a stale write was
    // dropped with no error, and the message marked handled. Marten 10.8 refuses the whole batch instead (marten#6502)
    [Fact]
    public async Task a_stale_write_still_fails_the_message()
    {
        var id = Guid.NewGuid();
        await using (var session = _host.DocumentStore().LightweightSession())
        {
            session.Store(new EagerAccount { Id = id, Name = "the first" });
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var tracked = await _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new RenameStaleAccount(id, "the handler's"));

        await using var query = _host.DocumentStore().QuerySession();
        (await query.LoadAsync<EagerAccount>(id, TestContext.Current.CancellationToken))!.Name
            .ShouldBe("the other session's");

        tracked.AllExceptions().ShouldHaveSingleItem().ShouldBeOfType<ConcurrencyException>();
    }

    [Fact]
    public async Task events_with_an_inline_snapshot_are_saved()
    {
        var id = Guid.NewGuid();
        await _host.SendMessageAndWaitAsync(new CountTwice(id));

        await using var query = _host.DocumentStore().QuerySession();
        (await query.LoadAsync<EagerTally>(id, TestContext.Current.CancellationToken))!.Count.ShouldBe(2);
    }

    private Task<ITrackedSession> redeliverAsync(IListenerCircuit circuit, Envelope envelope)
    {
        return _host.TrackActivity()
            .DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync(_ =>
            {
                envelope.WasPersistedInInbox = false;
                envelope.Status = EnvelopeStatus.Incoming;
                envelope.Attempts = 0;
                return circuit.EnqueueDirectlyAsync([envelope]);
            });
    }
}

public record FailsTheFirstTime(Guid Id);

public record SavesNothing(Guid Id);

public static class SavesNothingHandler
{
    // Taking the session is what makes the chain transactional
    public static void Handle(SavesNothing message, IDocumentSession session)
    {
    }
}

public record RenameStaleAccount(Guid Id, string Name);

public record CountTwice(Guid Id);

public record EagerCounted;

public class EagerAccount
{
    public Guid Id { get; set; }
    public string Name { get; set; } = "";
}

public class EagerTally
{
    public Guid Id { get; set; }
    public int Count { get; set; }

    public void Apply(EagerCounted _) => Count++;
}

public static class EagerWriteHandler
{
    public static async Task Handle(RenameStaleAccount message, IDocumentSession session, IDocumentStore store,
        CancellationToken token)
    {
        var account = await session.LoadAsync<EagerAccount>(message.Id, token);

        await using (var other = store.LightweightSession())
        {
            var theirs = await other.LoadAsync<EagerAccount>(message.Id, token);
            theirs!.Name = "the other session's";
            other.Store(theirs);
            await other.SaveChangesAsync(token);
        }

        account!.Name = message.Name;
        session.Store(account);
    }

    public static void Handle(CountTwice message, IDocumentSession session)
        => session.Events.StartStream<EagerTally>(message.Id, new EagerCounted(), new EagerCounted());
}

public class FirstAttemptFailure : Exception;

public class HandledOnce
{
    public Guid Id { get; set; }
}

public static class FailsTheFirstTimeHandler
{
    private static readonly Dictionary<Guid, int> _attempts = new();
    private static readonly Dictionary<Guid, int> _handled = new();

    public static void Reset()
    {
        lock (_attempts)
        {
            _attempts.Clear();
            _handled.Clear();
        }
    }

    public static int Handled(Guid id)
    {
        lock (_attempts) return _handled.GetValueOrDefault(id);
    }

    public static void Handle(FailsTheFirstTime message, IDocumentSession session)
    {
        lock (_attempts)
        {
            var attempt = _attempts[message.Id] = _attempts.GetValueOrDefault(message.Id) + 1;
            if (attempt == 1) throw new FirstAttemptFailure();

            _handled[message.Id] = _handled.GetValueOrDefault(message.Id) + 1;
        }

        session.Store(new HandledOnce { Id = message.Id });
    }
}
