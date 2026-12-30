using System.Collections.Concurrent;
using System.Data.Common;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.RDBMS.Sagas;
using Wolverine.Runtime;
using Wolverine.Sqlite;
using Wolverine.Tracking;

namespace ActorTransportTests;

// GH-7117. SQLite allows one writer for the whole file. An actor's message takes that write lock when the actor is saved,
// not before its handler runs, so the rest of the application goes on while a handler is busy. The save is still one
// transaction, and an ordinary saga is read and saved in one transaction, as before
[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
public class a_running_actor_leaves_the_sqlite_file_to_others_7117 : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"actors-7117-{Guid.NewGuid():N}.db");
    private IHost _host = null!;

    private string connectionString => $"Data Source={_file}";

    public async ValueTask InitializeAsync()
    {
        Ledger.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<Ledger>().IncludeType<LedgerReport>().IncludeType<NoteHandler>();

                opts.UseSqlitePersistenceAndTransport(connectionString).AutoProvision();
                opts.AddSagaType<Ledger>();
                opts.AddSagaType<LedgerReport>();
                opts.Policies.UseDurableLocalQueues();

                opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedSqliteQueues("ledgers", 1)));
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await executeAsync("create table if not exists audit (note text not null)");
    }

    public async ValueTask DisposeAsync()
    {
        NoteHandler.Release();
        Ledger.Release();
        await _host.StopAsync();
        _host.Dispose();

        using (var pooled = new SqliteConnection(connectionString)) SqliteConnection.ClearPool(pooled);
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_file + suffix);
    }

    private static CancellationToken token => TestContext.Current.CancellationToken;

    // One second: long enough for the short writes of Wolverine's own polling, and no save under test takes that long
    private async Task<SqliteConnection> openAsync()
    {
        var conn = new SqliteConnection($"{connectionString};Default Timeout=1");
        await conn.OpenAsync(token);
        return conn;
    }

    private async Task<int> executeAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await openAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return await cmd.ExecuteNonQueryAsync(token);
    }

    private async Task<long> countAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var conn = await openAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync(token));
    }

    // Another writer in the same file, which gets the write lock or is refused it
    private async Task<bool> canWriteAsync()
    {
        await using var conn = await openAsync();
        try
        {
            await using var tx = await conn.BeginTransactionAsync(token);
            await tx.RollbackAsync(token);
            return true;
        }
        catch (SqliteException e) when (e.SqliteErrorCode == 5)
        {
            return false;
        }
    }

    private async Task<Ledger?> loadAsync(Guid id) =>
        (Ledger?)await ((ISagaStateLoader)_host.GetRuntime().Storage).LoadSagaAsync(typeof(Ledger), typeof(Guid), id, token);

    private async Task sendAsync(object message) => await _host.MessageBus().SendAsync(message);

    private async Task<Guid> startAsync()
    {
        var id = Guid.NewGuid();
        await sendAsync(new OpenLedger(id));
        await untilAsync(async () => await loadAsync(id) != null);
        return id;
    }

    private static Task untilAsync(Func<bool> condition) => untilAsync(() => Task.FromResult(condition()));

    private static Task untilAsync(Func<bool> condition, TimeSpan timeout) =>
        untilAsync(() => Task.FromResult(condition()), timeout);

    private static async Task untilAsync(Func<Task<bool>> condition, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout ?? 30.Seconds());
        while (!await condition())
        {
            if (DateTimeOffset.UtcNow > deadline) throw new TimeoutException("The condition was never met");
            await Task.Delay(50, token);
        }
    }

    private static Task handlerIsRunningAsync() => Ledger.Running.Task.WaitAsync(30.Seconds(), token);

    [Fact]
    public async Task other_messages_are_sent_received_and_saved_while_a_handler_is_running()
    {
        var slow = await startAsync();
        var other = await startAsync();

        Ledger.Hold();
        await sendAsync(new AddSlowly(slow, "slow"));
        await handlerIsRunningAsync();

        // Another actor of the same slot, a new one, an ordinary saga and an ordinary handler on a durable queue
        await sendAsync(new Add(other, "quick"));
        await untilAsync(async () => (await loadAsync(other))!.Entries.Count == 1, 10.Seconds());
        await startAsync().WaitAsync(10.Seconds(), token);

        var report = Guid.NewGuid();
        await sendAsync(new StartReport(report));
        await untilAsync(async () => await countAsync("select count(*) from ledgerreport_saga where id = @id collate nocase",
            ("@id", report.ToString())) == 1, 10.Seconds());

        await sendAsync(new Note("while it runs"));
        await untilAsync(() => NoteHandler.Received.Contains("while it runs"), 10.Seconds());

        (await loadAsync(slow))!.Entries.ShouldBeEmpty();

        Ledger.Release();
        await untilAsync(async () => (await loadAsync(slow))!.Entries.Count == 1);
    }

    [Fact]
    public async Task the_message_that_creates_the_actor_leaves_the_file_free_too()
    {
        // Loads nothing and creates
        Ledger.Hold();
        var id = Guid.NewGuid();
        await sendAsync(new OpenLedgerSlowly(id));
        await handlerIsRunningAsync();

        (await canWriteAsync()).ShouldBeTrue();
        (await loadAsync(id)).ShouldBeNull();

        Ledger.Release();
        await untilAsync(async () => await loadAsync(id) != null);
    }

    [Fact]
    public async Task an_actor_loaded_from_the_file_leaves_it_free_too()
    {
        var id = await startAsync();
        _host.GetRuntime().ActorRuntime()!.AllSlots().Single().TryFind($"actor://ledger/{id}", out var activation).ShouldBeTrue();
        activation!.Evict();

        Ledger.Hold();
        await sendAsync(new AddSlowly(id, "loaded"));
        await handlerIsRunningAsync();

        (await canWriteAsync()).ShouldBeTrue();

        Ledger.Release();
        await untilAsync(async () => (await loadAsync(id))!.Entries.Count == 1);
    }

    [Fact]
    public async Task an_actor_asks_another_actor_in_the_same_file()
    {
        var asking = await startAsync();
        var asked = await startAsync();

        var answer = await _host.MessageBus().AskActorAsync<Total>(new AddThroughAnother(asking, asked, "passed on"), 20.Seconds(), token);

        answer.Entries.ShouldBe(1);
        (await loadAsync(asked))!.Entries.ShouldBe(["passed on"]);
        (await loadAsync(asking))!.Entries.ShouldBe(["other has 1"]);
    }

    [Fact]
    public async Task nothing_is_sent_or_stored_before_the_actor_is_saved()
    {
        var id = await startAsync();

        Ledger.Hold();
        await sendAsync(new AddSlowly(id, "note", Note: "after the commit"));
        await handlerIsRunningAsync();

        // The handler has sent its message and scheduled its reminder by now
        await Task.Delay(500.Milliseconds(), token);
        NoteHandler.Received.ShouldNotContain("after the commit");
        (await countAsync("select count(*) from wolverine_incoming_envelopes where message_type like '%Note'")).ShouldBe(0);
        (await countAsync("select count(*) from wolverine_actor_reminders")).ShouldBe(0);

        Ledger.Release();
        await untilAsync(() => NoteHandler.Received.Contains("after the commit"));

        (await loadAsync(id))!.Entries.ShouldBe(["note"]);
        (await countAsync("select count(*) from wolverine_actor_reminders")).ShouldBe(1);
    }

    [Fact]
    public async Task a_message_is_stored_as_it_was_when_the_handler_sent_it()
    {
        var id = await startAsync();

        // Its row is there until it has been handled
        NoteHandler.Hold();
        await sendAsync(new SendAndChange(id));
        await untilAsync(async () => await countAsync(
            "select count(*) from wolverine_incoming_envelopes where message_type like '%Note'") == 1);

        (await countAsync(
                "select count(*) from wolverine_incoming_envelopes where instr(body, cast('as sent' as blob)) > 0"))
            .ShouldBe(1);

        NoteHandler.Release();
        await untilAsync(() => NoteHandler.Received.Count > 0);
    }

    [Fact]
    public async Task a_failed_handler_saves_and_sends_nothing()
    {
        var id = await startAsync();

        await _host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .WaitForCondition(new DeadLettered()).SendMessageAndWaitAsync(new AddAndFail(id));

        (await loadAsync(id))!.Entries.ShouldBeEmpty();
        NoteHandler.Received.ShouldBeEmpty();
        (await countAsync("select count(*) from wolverine_actor_reminders")).ShouldBe(0);
        (await countAsync("select count(*) from wolverine_incoming_envelopes where message_type like '%Note'")).ShouldBe(0);
        (await canWriteAsync()).ShouldBeTrue();
    }

    [Fact]
    public async Task a_save_from_a_stale_copy_is_refused_and_run_again_on_the_saved_actor()
    {
        var id = await startAsync();

        Ledger.Hold();
        await sendAsync(new AddSlowly(id, "slow", Note: "sent once"));
        await handlerIsRunningAsync();

        // Another writer saves the actor while the handler is running
        (await executeAsync(
            "update ledger_saga set version = version + 1, body = replace(body, '\"Entries\":[]', '\"Entries\":[\"theirs\"]') where id = @id collate nocase",
            ("@id", id.ToString()))).ShouldBe(1);

        Ledger.Release();
        await untilAsync(async () => (await loadAsync(id))!.Entries.Count == 2);

        (await loadAsync(id))!.Entries.ShouldBe(["theirs", "slow"]);
        Ledger.Runs[id].ShouldBe(2);

        // What the refused attempt sent went with it
        await untilAsync(() => NoteHandler.Received.Contains("sent once"));
        await Task.Delay(500.Milliseconds(), token);
        NoteHandler.Received.ShouldBe(["sent once"]);
    }

    [Fact]
    public async Task an_actor_another_writer_created_meanwhile_is_not_overwritten()
    {
        var existing = await startAsync();
        await sendAsync(new Add(existing, "theirs"));
        await untilAsync(async () => (await loadAsync(existing))!.Entries.Count == 1);

        Ledger.Hold();
        var id = Guid.NewGuid();
        await sendAsync(new OpenLedgerSlowly(id));
        await handlerIsRunningAsync();

        (await executeAsync(
            "insert into ledger_saga (id, body, version) select @id, replace(body, @old, @id), version from ledger_saga where id = @old collate nocase",
            ("@id", id.ToString()), ("@old", existing.ToString()))).ShouldBe(1);

        Ledger.Release();
        await untilAsync(async () => await countAsync("select count(*) from wolverine_dead_letters") == 1);
        (await loadAsync(id))!.Entries.ShouldBe(["theirs"]);
    }

    [Fact]
    public async Task a_handler_that_asks_for_the_transaction_has_it_and_the_write_lock_from_the_start()
    {
        var id = await startAsync();

        Ledger.Hold();
        await sendAsync(new AddWithSql(id, "audited"));
        await handlerIsRunningAsync();
        (await canWriteAsync()).ShouldBeFalse();

        Ledger.Release();
        await untilAsync(async () => (await loadAsync(id))!.Entries.Count == 1);
        (await countAsync("select count(*) from audit where note = 'audited'")).ShouldBe(1);
        await untilAsync(() => NoteHandler.Received.Contains("audited"));

        // And all of it or nothing
        await _host.TrackActivity().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .WaitForCondition(new DeadLettered()).SendMessageAndWaitAsync(new AddWithSql(id, "fail"));
        (await countAsync("select count(*) from audit")).ShouldBe(1);
        (await loadAsync(id))!.Entries.ShouldBe(["audited"]);
    }

    [Fact]
    public async Task an_ordinary_saga_still_holds_the_write_lock_while_its_handler_runs()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartReport(id));
        await untilAsync(async () =>
            await countAsync("select count(*) from ledgerreport_saga where id = @id collate nocase", ("@id", id.ToString())) == 1);

        Ledger.Hold();
        await sendAsync(new WriteReport(id));
        await handlerIsRunningAsync();

        (await canWriteAsync()).ShouldBeFalse();
        Ledger.Release();
    }

    [Fact]
    public async Task the_generated_code_is_the_same_and_only_an_actors_storage_differs()
    {
        var ordinary = await storageOfAsync<LedgerReport>();
        ordinary.ShouldBeOfType<DatabaseSagaStorage<Guid, LedgerReport>>();

        var actor = await storageOfAsync<Ledger>();
        actor.ShouldNotBeOfType<DatabaseSagaStorage<Guid, Ledger>>();

        // The transaction is still around everything the handler method generates: fetched first, committed after
        foreach (var (message, handler) in new[] { (typeof(WriteReport), "ledgerReport.Handle("), (typeof(Add), "ledger.Handle(") })
        {
            _host.GetRuntime().Handlers.HandlerFor(message);
            var code = _host.GetRuntime().Handlers.ChainFor(message)!.SourceCode!;
            var fetched = code.IndexOf("RelationalSagaStorage.EnrollAndFetchSagaStorage<", StringComparison.Ordinal);
            var handled = code.IndexOf(handler, StringComparison.Ordinal);
            var saved = code.IndexOf(".SaveChangesAsync(", StringComparison.Ordinal);

            fetched.ShouldBeGreaterThan(0, code);
            handled.ShouldBeGreaterThan(fetched, code);
            saved.ShouldBeGreaterThan(handled, code);
        }
    }

    private async Task<object> storageOfAsync<T>() where T : Saga
    {
        await using var storage = await SagaSupport<Guid, T>
            .EnrollAndFetchSagaStorage(new MessageContext(_host.GetRuntime()));
        return storage;
    }

    private class DeadLettered : ITrackedCondition
    {
        private bool _completed;

        public void Record(EnvelopeRecord record)
        {
            if (record.MessageEventType == MessageEventType.MovedToErrorQueue) _completed = true;
        }

        public bool IsCompleted() => _completed;
    }
}

// Ignored by conventional discovery, for the other hosts of this assembly
[WolverineIgnore]
public class Ledger : Actor
{
    public static readonly ConcurrentDictionary<Guid, int> Runs = new();
    private static TaskCompletionSource _gate = new();
    public static TaskCompletionSource Running = new();

    public static void Reset()
    {
        Runs.Clear();
        NoteHandler.Release();
        NoteHandler.Received.Clear();
        _gate = new TaskCompletionSource();
        _gate.SetResult();
        Running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static void Hold()
    {
        _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public static void Release() => _gate.TrySetResult();

    public static bool IsHeld => Running.Task.IsCompleted && !_gate.Task.IsCompleted;

    public static Task WaitAsync()
    {
        Running.TrySetResult();
        return _gate.Task;
    }

    public Guid Id { get; set; }
    public List<string> Entries { get; set; } = [];

    public static Ledger Start(OpenLedger command) => new() { Id = command.Id };

    public static async Task<Ledger> Start(OpenLedgerSlowly command)
    {
        await WaitAsync();
        return new Ledger { Id = command.Id };
    }

    public void Handle(Add command) => Entries.Add(command.Entry);

    public async Task Handle(AddSlowly command, IMessageContext context)
    {
        Runs.AddOrUpdate(Id, 1, (_, n) => n + 1);
        if (command.Note != null)
        {
            await context.SendAsync(new Note(command.Note));
            ScheduleReminder("later", new Add(Id, "reminded"), TimeSpan.FromHours(1));
        }

        await WaitAsync();
        Entries.Add(command.Entry);
    }

    public async Task Handle(SendAndChange command, IMessageContext context)
    {
        var note = new Note("as sent");
        await context.SendAsync(note);
        note.Text = "changed afterwards";
        Entries.Add("sent");
    }

    public async Task Handle(AddAndFail command, IMessageContext context)
    {
        Entries.Add("failed");
        ScheduleReminder("later", new Add(Id, "reminded"), TimeSpan.FromHours(1));
        await context.SendAsync(new Note("failed"));
        throw new InvalidOperationException("The ledger is closed");
    }

    [SqlTransaction]
    public async Task Handle(AddWithSql command, DbTransaction tx, IMessageContext context)
    {
        await using var cmd = tx.Connection!.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "insert into audit (note) values ($note)";
        cmd.Parameters.Add(new SqliteParameter("$note", command.Entry));
        await cmd.ExecuteNonQueryAsync();

        await context.SendAsync(new Note(command.Entry));
        await WaitAsync();

        Entries.Add(command.Entry);
        if (command.Entry == "fail") throw new InvalidOperationException("The ledger is closed");
    }

    public Total Handle(AddAndCount command)
    {
        Entries.Add(command.Entry);
        return new Total(Entries.Count);
    }

    public async Task<Total> Handle(AddThroughAnother command, IMessageContext context)
    {
        var total = await context.AskActorAsync<Total>(new AddAndCount(command.Other, command.Entry), TimeSpan.FromSeconds(10));
        Entries.Add($"other has {total.Entries}");
        return total;
    }
}

[WolverineIgnore]
public class LedgerReport : Saga
{
    public Guid Id { get; set; }
    public bool Written { get; set; }

    public static LedgerReport Start(StartReport command) => new() { Id = command.Id };

    public async Task Handle(WriteReport command)
    {
        await Ledger.WaitAsync();
        Written = true;
    }
}

[WolverineIgnore]
public class NoteHandler
{
    public static readonly ConcurrentQueue<string> Received = new();
    private static TaskCompletionSource? _gate;

    public static void Hold() => _gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

    public static void Release() => _gate?.TrySetResult();

    public static async Task Handle(Note note)
    {
        if (_gate is { } gate) await gate.Task;
        Received.Enqueue(note.Text);
    }
}

public record OpenLedger(Guid Id);

public record OpenLedgerSlowly(Guid Id);

public record Add(Guid Id, string Entry);

public record AddSlowly(Guid Id, string Entry, string? Note = null);

public record SendAndChange(Guid Id);

public record AddAndFail(Guid Id);

public record AddWithSql(Guid Id, string Entry);

public record AddAndCount(Guid Id, string Entry);

public record AddThroughAnother(Guid Id, Guid Other, string Entry);

public record Total(int Entries);

public record StartReport(Guid Id);

public record WriteReport(Guid Id);

public class Note(string text)
{
    public string Text { get; set; } = text;
}
