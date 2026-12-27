using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Polecat;
using Polecat.Linq;
using Polecat.Services;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.ComplianceTests;
using Wolverine.ErrorHandling;
using Wolverine.Persistence.EventSourcing;
using Wolverine.Polecat;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Util;
using Xunit;

namespace PolecatTests;

/// <summary>
/// The host <see cref="deduplication_rides_the_polecat_transaction" /> shares across its tests: one per class rather than one per test. Each test still resets Wolverine's tables (the deduplication table among them), deletes the documents and zeroes the handlers' static counters first.
/// </summary>
public class DeduplicationRidesThePolecatTransactionHost : IAsyncLifetime
{
    public const string SchemaName = "tx_dedup";

    public IHost TheHost { get; private set; } = null!;

    public async ValueTask InitializeAsync()
    {
        TheHost = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(RecordPolecatPaymentHandler))
                    .IncludeType(typeof(FailingPolecatPaymentHandler))
                    .IncludeType(typeof(OptionallyKeyedPolecatHandler))
                    .IncludeType(typeof(SwallowedCommitPolecatHandler))
                    .IncludeType(typeof(PolecatRacingHandler))
                    .IncludeType(typeof(ShortWindowPolecatPaymentHandler))
                    .IncludeType(typeof(AdjustPolecatLedgerItselfHandler))
                    .IncludeType(typeof(SelfSavingPolecatPaymentHandler))
                    .IncludeType(typeof(FailAfterCommitPolecatPaymentHandler));

                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Durability.MessageDeduplicationMode = MessageDeduplicationMode.CompareByHash;
                opts.Durability.DeduplicationWindow = 1.Hours();

                // Discard rather than retry, so each Send is exactly one handler attempt and the
                // poison-check assertions below are counts rather than races.
                opts.OnException<DivideByZeroException>().Discard();

                opts.Services.AddPolecat(m =>
                {
                    m.ConnectionString = Servers.SqlServerConnectionString;
                    m.DatabaseSchemaName = SchemaName;
                    m.Listeners.Add(new FailAfterCommitPolecatListener());
                }).IntegrateWithWolverine();
            }).StartAsync(cancellationToken: TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        await TheHost.StopAsync();
        TheHost.Dispose();
    }
}

/// <summary>
/// GH-4570, the Polecat half of GH-4505. A logical deduplication claim on a Polecat-transactional chain is
/// written INSIDE the Polecat session's transaction rather than on a connection of its own.
/// </summary>
/// <remarks>
/// <para>
/// The Marten twin queues an <c>IStorageOperation</c> onto the session's unit of work. That is not
/// available here: Wolverine's message store on Polecat is built from
/// <c>SqlClientFactory.CreateDataSource(connectionString)</c> — the same SQL Server database, a different
/// connection pool — so the claim is enlisted as an <c>ITransactionParticipant</c>, which is handed the
/// live connection and transaction.
/// </para>
/// <para>
/// These assert on the generated source as well as on behaviour. A results-only test passes identically
/// against the claim-and-release implementation, which is exactly what this replaces.
/// </para>
/// </remarks>
public class deduplication_rides_the_polecat_transaction : IAsyncLifetime,
    IClassFixture<DeduplicationRidesThePolecatTransactionHost>
{
    private const string SchemaName = DeduplicationRidesThePolecatTransactionHost.SchemaName;

    private readonly ITestOutputHelper _output;
    private readonly IHost _host;

    public deduplication_rides_the_polecat_transaction(ITestOutputHelper output,
        DeduplicationRidesThePolecatTransactionHost fixture)
    {
        _output = output;
        _host = fixture.TheHost;
    }

    public async ValueTask InitializeAsync()
    {
        await _host.ResetResourceState();

        // ResetResourceState clears Wolverine's own tables, the deduplication table included, but leaves
        // the application's Polecat documents alone -- and the race test counts them. Without this the
        // class passes on a virgin database and fails on every rerun.
        await _host.DocumentStore().Advanced.Clean.DeleteAllDocumentsAsync();

        RecordPolecatPaymentHandler.Received.Clear();
        OptionallyKeyedPolecatHandler.Received.Clear();
        ShortWindowPolecatPaymentHandler.Received.Clear();
        FailingPolecatPaymentHandler.Attempts = 0;
        SelfSavingPolecatPaymentHandler.Attempts = 0;
        PolecatRacingHandler.Arrived = 0;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    private string sourceFor<T>()
    {
        _host.GetRuntime().Handlers.HandlerFor<T>();
        var chain = _host.GetRuntime().Handlers.ChainFor<T>();
        chain.ShouldNotBeNull();
        chain.SourceCode.ShouldNotBeNull();
        _output.WriteLine(chain.SourceCode);
        return chain.SourceCode;
    }

    [Fact]
    public void a_write_aggregate_of_the_aggregate_itself_rides_the_transaction()
    {
        // GH-5205. The workflow applies the Polecat transaction itself, and nothing else on the chain names Polecat
        var code = sourceFor<AdjustPolecatLedgerItself>();

        code.ShouldContain($"{nameof(IPolecatDeduplicator.QueueClaim)}(documentSession");
        code.ShouldNotContain("ReleaseAsync");
    }

    [Fact]
    public async Task a_replay_on_a_write_aggregate_of_the_aggregate_itself_is_discarded()
    {
        var ledgerId = Guid.NewGuid();
        await using (var session = _host.DocumentStore().LightweightSession())
        {
            session.Events.StartStream<PolecatLedger>(ledgerId, new PolecatLedgerOpened());
            await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        var options = new DeliveryOptions { DeduplicationId = "adjust-" + ledgerId };
        await _host.SendMessageAndWaitAsync(new AdjustPolecatLedgerItself(ledgerId, 5), options);
        await _host.SendMessageAndWaitAsync(new AdjustPolecatLedgerItself(ledgerId, 7), options);

        await using var query = _host.DocumentStore().QuerySession();
        var events = await query.Events.FetchStreamAsync(ledgerId, token: TestContext.Current.CancellationToken);
        events.Select(x => x.Data).OfType<PolecatLedgerAdjusted>().ShouldHaveSingleItem().Amount.ShouldBe(5);
    }

    [Fact]
    public void the_claim_is_enlisted_in_the_transaction_and_nothing_is_released()
    {
        var code = sourceFor<RecordPolecatPayment>();

        // Enlisted on the session, so it commits with the handler's work...
        code.ShouldContain($"{nameof(IPolecatDeduplicator.QueueClaim)}(documentSession");

        // ...and therefore there is no compensating release, no try/finally around the chain to hold one,
        // and no status-code test to decide whether to run it.
        code.ShouldNotContain("ReleaseAsync");
        code.ShouldNotContain("deduplicatedExecutionThrew");
    }

    // GH-5613
    [Fact]
    public async Task a_committed_claim_counts_as_claimed_and_its_repeat_as_a_duplicate()
    {
        using var outcomes = new MessageDeduplicationOutcomeListener(_host);
        var id = Guid.NewGuid().ToString();

        await _host.SendMessageAndWaitAsync(new RecordPolecatPayment("first"), new DeliveryOptions { DeduplicationId = id });
        await _host.SendMessageAndWaitAsync(new RecordPolecatPayment("repeat"), new DeliveryOptions { DeduplicationId = id });

        outcomes.All.Select(x => x.Outcome).ShouldBe(["claimed", "duplicate"]);
        outcomes.All.ShouldAllBe(x => x.Handler == typeof(RecordPolecatPaymentHandler).FullName &&
                                      x.MessageType == typeof(RecordPolecatPayment).ToMessageTypeName());
    }

    [Fact]
    public async Task a_handler_that_throws_counts_nothing()
    {
        using var outcomes = new MessageDeduplicationOutcomeListener(_host);

        await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new FailingPolecatPayment(), new DeliveryOptions { DeduplicationId = Guid.NewGuid().ToString() });

        outcomes.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_message_without_an_id_counts_nothing()
    {
        using var outcomes = new MessageDeduplicationOutcomeListener(_host);

        await _host.SendMessageAndWaitAsync(new OptionallyKeyedPolecat("unkeyed"));
        outcomes.All.ShouldBeEmpty();

        await _host.SendMessageAndWaitAsync(new OptionallyKeyedPolecat("keyed"),
            new DeliveryOptions { DeduplicationId = Guid.NewGuid().ToString() });
        outcomes.All.Select(x => x.Outcome).ShouldBe(["claimed"]);
    }

    [Fact]
    public async Task a_failed_commit_that_middleware_swallows_counts_nothing()
    {
        using var outcomes = new MessageDeduplicationOutcomeListener(_host);

        await _host.SendMessageAndWaitAsync(new SwallowedCommitPolecat(),
            new DeliveryOptions { DeduplicationId = Guid.NewGuid().ToString() });

        SwallowedCommitPolecatHandler.Swallowed.ShouldBe(1);
        outcomes.All.ShouldBeEmpty();
    }

    [Fact]
    public async Task a_failure_after_the_database_commit_still_counts_as_claimed()
    {
        using var outcomes = new MessageDeduplicationOutcomeListener(_host);
        var id = Guid.NewGuid().ToString();

        await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new FailAfterCommitPolecatPayment(), new DeliveryOptions { DeduplicationId = id });

        (await claimCountAsync(id)).ShouldBe(1);

        await _host.SendMessageAndWaitAsync(new FailAfterCommitPolecatPayment(), new DeliveryOptions { DeduplicationId = id });

        outcomes.For(typeof(FailAfterCommitPolecatPaymentHandler)).ShouldBe(["claimed", "duplicate"]);
    }

    [Fact]
    public async Task the_first_message_runs_and_a_replay_of_the_same_id_is_discarded()
    {
        await _host.SendMessageAndWaitAsync(new RecordPolecatPayment("first"),
            new DeliveryOptions { DeduplicationId = "invoice-17" });

        // Same logical id, different payload, different Envelope.Id.
        await _host.SendMessageAndWaitAsync(new RecordPolecatPayment("second"),
            new DeliveryOptions { DeduplicationId = "invoice-17" });

        RecordPolecatPaymentHandler.Received.ShouldHaveSingleItem().ShouldBe("first");

        // And the claim really is in the database, committed by the Polecat transaction rather than by a
        // connection of its own.
        (await claimCountAsync("invoice-17")).ShouldBe(1);
    }

    [Fact]
    public async Task different_logical_ids_both_run()
    {
        await _host.SendMessageAndWaitAsync(new RecordPolecatPayment("a"),
            new DeliveryOptions { DeduplicationId = "invoice-a" });
        await _host.SendMessageAndWaitAsync(new RecordPolecatPayment("b"),
            new DeliveryOptions { DeduplicationId = "invoice-b" });

        RecordPolecatPaymentHandler.Received.ShouldBe(["a", "b"]);
    }

    [Fact]
    public async Task a_handler_that_throws_never_claimed_the_id_at_all()
    {
        // The single most damaging way to get this wrong: the failed attempt leaves its claim behind,
        // every retry is refused as a duplicate of its own failure, and the work is silently never done.
        // Claim-and-release survives this by DELETING the claim; here there is nothing to delete, because
        // SaveChangesAsync never ran.
        await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new FailingPolecatPayment(),
                new DeliveryOptions { DeduplicationId = "poison" });

        FailingPolecatPaymentHandler.Attempts.ShouldBe(1);
        (await claimCountAsync("poison")).ShouldBe(0);

        await _host.TrackActivity().DoNotAssertOnExceptionsDetected()
            .SendMessageAndWaitAsync(new FailingPolecatPayment(),
                new DeliveryOptions { DeduplicationId = "poison" });

        FailingPolecatPaymentHandler.Attempts.ShouldBe(2);
    }

    [Fact]
    public async Task an_unkeyed_message_on_an_optional_chain_costs_no_round_trip()
    {
        var code = sourceFor<OptionallyKeyedPolecat>();
        code.ShouldContain("if (!string.IsNullOrWhiteSpace(");

        await _host.SendMessageAndWaitAsync(new OptionallyKeyedPolecat("x"));
        await _host.SendMessageAndWaitAsync(new OptionallyKeyedPolecat("y"));

        OptionallyKeyedPolecatHandler.Received.ShouldBe(["x", "y"]);
    }

    [Fact]
    public async Task the_claim_is_written_even_when_it_is_the_only_thing_in_the_unit_of_work()
    {
        // A commit with nothing else enlisted is the case that silently does nothing if the claim is not
        // real outstanding work. Polecat needed an upstream fix (polecat#161, shipped in 4.2.1) so that
        // SaveChangesAsync still runs queued ITransactionParticipants with no document operations
        // outstanding, and a claim-only commit is exactly that shape.
        await _host.SendMessageAndWaitAsync(new OptionallyKeyedPolecat("only"),
            new DeliveryOptions { DeduplicationId = "only-claim" });

        (await claimCountAsync("only-claim")).ShouldBe(1);
    }

    [Fact]
    public async Task the_loser_of_a_concurrent_race_is_discarded_rather_than_dead_lettered()
    {
        // The one duplicate an uncommitted claim cannot detect: both callers read "not claimed" -- because
        // neither claim is committed yet and so neither is visible to the other -- both enlist the INSERT,
        // and the second to commit trips the deduplication table's primary key.
        //
        // The barrier is the point. Two concurrent sends would pass just as happily against a build with no
        // commit-race handling at all, because the optimistic check refuses the second one whenever the
        // first has already committed. PolecatRacingHandler holds BOTH executions past their check before
        // either is allowed to commit, so the collision is forced rather than hoped for.
        using var outcomes = new MessageDeduplicationOutcomeListener(_host);
        var bus = _host.MessageBus();
        var command = new PolecatRacingCommand();

        await Task.WhenAll(
            bus.InvokeAsync(command, TestContext.Current.CancellationToken, timeout: 30.Seconds()),
            bus.InvokeAsync(command, TestContext.Current.CancellationToken, timeout: 30.Seconds()));

        PolecatRacingHandler.Arrived.ShouldBe(2, "both executions must get past the check for this to be a race");

        // Both ran, one commit survived. The loser came out as the ordinary refusal rather than an
        // exception -- InvokeAsync rethrows, so an unconverted SqlException would have failed the await.
        await using var query = _host.DocumentStore().QuerySession();
        var written = await query.Query<PolecatPaymentRecord>()
            .CountAsync(x => x.Name == PolecatRacingHandler.Marker, TestContext.Current.CancellationToken);

        written.ShouldBe(1);
        (await claimCountAsync(PolecatRacingHandler.DeduplicationId)).ShouldBe(1);

        outcomes.For(typeof(PolecatRacingHandler)).Order().ShouldBe(["claimed", "duplicate"]);
    }

    [Fact]
    public void a_handler_window_is_passed_to_the_enlisted_claim()
    {
        var code = sourceFor<ShortWindowPolecatPayment>();

        code.ShouldContain(
            $", System.TimeSpan.FromTicks({TimeSpan.FromSeconds(60).Ticks}), null);");
        code.ShouldContain($"{nameof(IPolecatDeduplicator.QueueClaim)}(documentSession");

        // A chain without a window keeps the original call
        sourceFor<RecordPolecatPayment>().ShouldNotContain("System.TimeSpan.FromTicks(");
    }

    [Fact]
    public async Task an_id_claimed_with_a_short_window_is_accepted_again_once_that_window_has_passed()
    {
        var before = DateTimeOffset.UtcNow;

        await _host.SendMessageAndWaitAsync(new ShortWindowPolecatPayment("first"),
            new DeliveryOptions { DeduplicationId = "short-window" });
        await _host.SendMessageAndWaitAsync(new RecordPolecatPayment("first"),
            new DeliveryOptions { DeduplicationId = "default-window" });

        (await expiresAsync("short-window"))
            .ShouldBeInRange(before.AddSeconds(55), DateTimeOffset.UtcNow.AddSeconds(65));

        // Reap as if two minutes had passed: past the handler's 60 seconds, inside the host's hour
        var deleted = await _host.GetRuntime().Storage.Deduplication
            .DeleteExpiredAsync(DateTimeOffset.UtcNow.AddMinutes(2), TestContext.Current.CancellationToken);
        deleted.ShouldBe(1);

        await _host.SendMessageAndWaitAsync(new ShortWindowPolecatPayment("second"),
            new DeliveryOptions { DeduplicationId = "short-window" });
        await _host.SendMessageAndWaitAsync(new RecordPolecatPayment("second"),
            new DeliveryOptions { DeduplicationId = "default-window" });

        ShortWindowPolecatPaymentHandler.Received.ShouldBe(["first", "second"]);
        RecordPolecatPaymentHandler.Received.ShouldHaveSingleItem().ShouldBe("first");
    }

    [Fact]
    public async Task a_handler_that_saves_its_own_session_is_not_a_duplicate_of_itself()
    {
        await _host.SendMessageAndWaitAsync(new SelfSavingPolecatPayment("self-saving"),
            new DeliveryOptions { DeduplicationId = "self-saving" });

        SelfSavingPolecatPaymentHandler.Attempts.ShouldBe(1);
        (await recordCountAsync("self-saving-saved")).ShouldBe(1);
        (await recordCountAsync("self-saving-after")).ShouldBe(1);
        (await claimCountAsync("self-saving")).ShouldBe(1);
    }

    [Fact]
    public async Task a_claim_rolled_back_with_its_save_is_written_by_the_next_save_and_only_by_that_one()
    {
        await using var session = _host.DocumentStore().LightweightSession();
        _host.Services.GetRequiredService<IPolecatDeduplicator>().QueueClaim(session, "rolled-back", null);

        // Participants run in the order they were enlisted, so the claim's INSERT has run when this throws
        session.AddTransactionParticipant(new FailsOncePolecatParticipant());

        await Should.ThrowAsync<DivideByZeroException>(() =>
            session.SaveChangesAsync(TestContext.Current.CancellationToken));
        (await claimCountAsync("rolled-back")).ShouldBe(0);

        await session.SaveChangesAsync(TestContext.Current.CancellationToken);
        (await claimCountAsync("rolled-back")).ShouldBe(1);

        session.Store(new PolecatPaymentRecord { Id = Guid.NewGuid(), Name = "after-the-claim" });
        await session.SaveChangesAsync(TestContext.Current.CancellationToken);

        (await recordCountAsync("after-the-claim")).ShouldBe(1);
        (await claimCountAsync("rolled-back")).ShouldBe(1);
    }

    private async Task<int> recordCountAsync(string name)
    {
        await using var query = _host.DocumentStore().QuerySession();
        return await query.Query<PolecatPaymentRecord>()
            .CountAsync(x => x.Name == name, TestContext.Current.CancellationToken);
    }

    private class FailsOncePolecatParticipant : ITransactionParticipant
    {
        private bool _failed;

        public Task BeforeCommitAsync(SqlConnection connection, SqlTransaction transaction, CancellationToken token)
        {
            if (_failed) return Task.CompletedTask;

            _failed = true;
            throw new DivideByZeroException("fails the first save");
        }
    }

    private static async Task<DateTimeOffset> expiresAsync(string key)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select expires from {SchemaName}.wolverine_deduplication_hashed where deduplication_id = @id";
        cmd.Parameters.AddWithValue("@id", key);

        await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
        (await reader.ReadAsync(TestContext.Current.CancellationToken)).ShouldBeTrue();

        return await reader.GetFieldValueAsync<DateTimeOffset>(0, TestContext.Current.CancellationToken);
    }

    private static async Task<int> claimCountAsync(string key)
    {
        await using var conn = new SqlConnection(Servers.SqlServerConnectionString);
        await conn.OpenAsync(TestContext.Current.CancellationToken);

        await using var cmd = conn.CreateCommand();
        cmd.CommandText =
            $"select count(*) from {SchemaName}.wolverine_deduplication_hashed where deduplication_id = @id";
        cmd.Parameters.AddWithValue("@id", key);

        return (int)(await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken))!;
    }
}

public record RecordPolecatPayment(string Name);

public record FailingPolecatPayment;

public record OptionallyKeyedPolecat(string Name);

public record ShortWindowPolecatPayment(string Name);

public class PolecatPaymentRecord
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
}

public static class ShortWindowPolecatPaymentHandler
{
    public static readonly List<string> Received = [];

    [Deduplicated(WindowInSeconds = 60)]
    [Transactional]
    public static void Handle(ShortWindowPolecatPayment message, IDocumentSession session)
    {
        Received.Add(message.Name);
        session.Store(new PolecatPaymentRecord { Id = Guid.NewGuid(), Name = message.Name });
    }
}

public static class RecordPolecatPaymentHandler
{
    public static readonly List<string> Received = [];

    [Deduplicated]
    [Transactional]
    public static void Handle(RecordPolecatPayment message, IDocumentSession session)
    {
        Received.Add(message.Name);
        session.Store(new PolecatPaymentRecord { Id = Guid.NewGuid(), Name = message.Name });
    }
}

public record SelfSavingPolecatPayment(string Name);

public static class SelfSavingPolecatPaymentHandler
{
    public static int Attempts;

    [Deduplicated]
    [Transactional]
    public static async Task Handle(SelfSavingPolecatPayment message, IDocumentSession session)
    {
        Attempts++;

        session.Store(new PolecatPaymentRecord { Id = Guid.NewGuid(), Name = message.Name + "-saved" });
        await session.SaveChangesAsync();

        session.Store(new PolecatPaymentRecord { Id = Guid.NewGuid(), Name = message.Name + "-after" });
    }
}

public static class FailingPolecatPaymentHandler
{
    public static int Attempts;

    [Deduplicated]
    [Transactional]
    public static void Handle(FailingPolecatPayment message, IDocumentSession session)
    {
        Attempts++;

        // Written first, so the test proves the ROLLBACK took the claim rather than proving the handler
        // never got far enough to enlist anything.
        session.Store(new PolecatPaymentRecord { Id = Guid.NewGuid(), Name = "doomed" });

        throw new DivideByZeroException("nope");
    }
}

public record SwallowedCommitPolecat;

public static class SwallowedCommitPolecatHandler
{
    public static int Swallowed;

    [Deduplicated]
    [Transactional]
    public static void Handle(SwallowedCommitPolecat message, IDocumentSession session)
    {
        session.Store(new PolecatPaymentRecord { Id = Guid.NewGuid(), Name = "swallowed" });
        session.QueueSqlCommand("insert into no_such_table_5613 values (1)");
    }

    public static void OnException(SqlException e) => Interlocked.Increment(ref Swallowed);
}

public record FailAfterCommitPolecatPayment;

public class FailAfterCommitPolecatMarker
{
    public Guid Id { get; set; }
}

public class FailAfterCommitPolecatListener : IDocumentSessionListener
{
    public Task BeforeSaveChangesAsync(IDocumentSession session, CancellationToken token) => Task.CompletedTask;

    public Task AfterCommitAsync(IDocumentSession session, IChangeSet commit, CancellationToken token)
    {
        if (commit.Inserted.OfType<FailAfterCommitPolecatMarker>().Any())
        {
            throw new DivideByZeroException("A session listener failed after the database commit");
        }

        return Task.CompletedTask;
    }
}

public static class FailAfterCommitPolecatPaymentHandler
{
    [Deduplicated]
    [Transactional]
    public static void Handle(FailAfterCommitPolecatPayment message, IDocumentSession session)
        => session.Insert(new FailAfterCommitPolecatMarker { Id = Guid.NewGuid() });
}

public static class OptionallyKeyedPolecatHandler
{
    public static readonly List<string> Received = [];

    [Deduplicated(Required = false)]
    [Transactional]
    public static void Handle(OptionallyKeyedPolecat message, IDocumentSession session)
    {
        Received.Add(message.Name);
    }
}

/// <summary>
/// Carries its own deduplication id, so two concurrent <c>InvokeAsync</c> calls collide on one key without
/// a <c>DeliveryOptions</c> at each call site.
/// </summary>
[Deduplicated(Source = ValueSource.InputMember, Key = nameof(Key))]
public record PolecatRacingCommand
{
    public string Key => PolecatRacingHandler.DeduplicationId;
}

/// <summary>
/// Holds both executions past the deduplication check before either commits, which is what makes the
/// commit-time collision deterministic rather than a matter of timing.
/// </summary>
public static class PolecatRacingHandler
{
    public const string DeduplicationId = "forced-race";
    public const string Marker = "racer";

    public static int Arrived;

    private static readonly TaskCompletionSource _bothArrived =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Transactional]
    public static async Task Handle(PolecatRacingCommand command, IDocumentSession session)
    {
        session.Store(new PolecatPaymentRecord { Id = Guid.NewGuid(), Name = Marker });

        if (Interlocked.Increment(ref Arrived) == 2)
        {
            _bothArrived.TrySetResult();
        }

        // Bounded, so a build that somehow lets only one execution through fails on the assertion rather
        // than hanging the suite.
        await _bothArrived.Task.WaitAsync(30.Seconds());
    }
}

public record PolecatLedgerOpened;

public record PolecatLedgerAdjusted(int Amount);

public class PolecatLedger
{
    public Guid Id { get; set; }
    public int Balance { get; set; }

    public void Apply(PolecatLedgerOpened _)
    {
    }

    public void Apply(PolecatLedgerAdjusted e) => Balance += e.Amount;
}

public record AdjustPolecatLedgerItself(Guid PolecatLedgerId, int Amount);

/// <summary>GH-5205. The aggregate itself rather than its IEventStream, so nothing in the signature names Polecat.</summary>
public static class AdjustPolecatLedgerItselfHandler
{
    [Deduplicated]
    public static Events Handle(AdjustPolecatLedgerItself command, [WriteAggregate] PolecatLedger ledger)
        => [new PolecatLedgerAdjusted(command.Amount)];
}
