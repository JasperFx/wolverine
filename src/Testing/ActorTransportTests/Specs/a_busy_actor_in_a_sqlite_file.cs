using Bobcat;
using Bobcat.Engine;
using Bobcat.Xunit;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Hosting;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.Sqlite;
using Wolverine.Tracking;

namespace ActorTransportTests.Specs;

// GH-7117. A SQLite file has one writer at a time. An actor's message takes the write lock when the actor is saved, not
// before its handler runs. a_running_actor_leaves_the_sqlite_file_to_others_7117 has the rest of it, with the same actor
[Trait(ActorBackends.Trait, ActorBackends.Sqlite)]
[BobcatFeature("A busy actor in a SQLite file")]
public class a_busy_actor_in_a_sqlite_file : IAsyncLifetime
{
    private readonly string _file = Path.Combine(Path.GetTempPath(), $"actor-specs-busy-{Guid.NewGuid():N}.db");
    private readonly Dictionary<string, Guid> _ledgers = new();
    private IHost _host = null!;

    // One second: long enough for the short writes of Wolverine's own polling, and far shorter than a held lock
    private string ConnectionString => $"Data Source={_file};Default Timeout=1";

    public async ValueTask InitializeAsync()
    {
        Ledger.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.ServiceName = "ActorSpecsBusySqlite";
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<Ledger>();

                opts.UseSqlitePersistenceAndTransport($"Data Source={_file}").AutoProvision();
                opts.AddSagaType<Ledger>();
                opts.UseActors(actors => actors.GlobalPartitioned(t => t.UseShardedSqliteQueues("ledgers", 1)));
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        Ledger.Release();
        await _host.StopAsync();
        _host.Dispose();

        SqliteConnection.ClearAllPools();
        foreach (var suffix in new[] { "", "-wal", "-shm" }) File.Delete(_file + suffix);
    }

    [BobcatSpec(Rule = "While an actor's handler is running, the rest of the application can write to the same SQLite file")]
    public async Task another_actor_is_saved_while_a_handler_is_running()
    {
        await GivenAnOpenLedger("travel");
        await GivenAnOpenLedger("office");
        await GivenAHandlerThatIsStillRunning("travel", "flights");

        await WhenAnEntryIsSentTo("office", "paper");

        await ThenTheSavedEntriesOf("office", "paper");
        ThenTheHandlerIsStillRunning("travel");
        await ThenTheSavedEntriesOf("travel", "(none)");
    }

    [BobcatSpec(Rule = "While an actor's handler is running, the rest of the application can write to the same SQLite file")]
    public async Task a_plain_sql_write_succeeds_while_a_handler_is_running()
    {
        await GivenAnOpenLedger("travel");
        await GivenATableOfTheApplicationsOwn("receipts");
        await GivenAHandlerThatIsStillRunning("travel", "flights");

        await WhenARowIsInsertedOnAnotherConnection("receipts");

        await ThenTheTableHasRows("receipts", 1);
        ThenTheHandlerIsStillRunning("travel");
    }

    [BobcatSpec(Rule = "The actor is saved once its handler has finished")]
    public async Task the_busy_actor_is_saved_when_its_handler_has_finished()
    {
        await GivenAnOpenLedger("travel");
        await GivenAnOpenLedger("office");
        await GivenAHandlerThatIsStillRunning("travel", "flights");
        await GivenAnEntrySavedMeanwhile("office", "paper");

        WhenTheHandlerFinishes("travel");

        await ThenTheSavedEntriesOf("travel", "flights");
        await ThenTheSavedEntriesOf("office", "paper");
    }

    [Given("the ledger {name} is an actor in a SQLite file")]
    public async Task GivenAnOpenLedger(string name)
    {
        var id = _ledgers[name] = Guid.NewGuid();
        await _host.MessageBus().SendAsync(new OpenLedger(id));
        await SpecAssert.EventuallyAsync($"ledger {name}", async () => await loadAsync(name) != null, true,
            timeout: 30.Seconds());
    }

    [Given("the ledger {name} is adding {entry}, and its handler takes a while")]
    public async Task GivenAHandlerThatIsStillRunning(string name, string entry)
    {
        Ledger.Hold();
        await _host.MessageBus().SendAsync(new AddSlowly(_ledgers[name], entry));
        await Ledger.Running.Task.WaitAsync(30.Seconds());
    }

    [Given("the application has a table {table} of its own in that file")]
    public Task GivenATableOfTheApplicationsOwn(string table) => executeAsync($"create table {table} (id integer primary key)");

    [Given("{entry} has been added to the ledger {name} meanwhile")]
    public async Task GivenAnEntrySavedMeanwhile(string name, string entry)
    {
        await WhenAnEntryIsSentTo(name, entry);
        await ThenTheSavedEntriesOf(name, entry);
    }

    [When("{entry} is sent to the ledger {name}")]
    public async Task WhenAnEntryIsSentTo(string name, string entry) =>
        await _host.MessageBus().SendAsync(new Add(_ledgers[name], entry));

    [When("a row is inserted into {table} on a connection of the application's own")]
    public Task WhenARowIsInsertedOnAnotherConnection(string table) => executeAsync($"insert into {table} default values");

    [When("the handler of the ledger {name} finishes")]
    public void WhenTheHandlerFinishes(string name) => Ledger.Release();

    [Then("the ledger {name} in the file has the entries {entries}")]
    public Task ThenTheSavedEntriesOf(string name, string entries) =>
        SpecAssert.EventuallyAsync($"saved entries of {name}", async () =>
        {
            var saved = (await loadAsync(name))!.Entries;
            return saved.Count == 0 ? "(none)" : string.Join(", ", saved);
        }, entries, timeout: 10.Seconds());

    [Then("the table {table} has {count} row(s)")]
    public async Task ThenTheTableHasRows(string table, int count)
    {
        await using var conn = await openAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = $"select count(*) from {table}";
        SpecAssert.Check($"rows of {table}", Convert.ToInt32(await cmd.ExecuteScalarAsync()), count);
    }

    [Then("the handler of the ledger {name} is still running")]
    public void ThenTheHandlerIsStillRunning(string name) =>
        SpecAssert.Fact(Ledger.IsHeld, $"the handler of {name} is still running");

    private async Task<Ledger?> loadAsync(string name) =>
        (Ledger?)await ((ISagaStateLoader)_host.GetRuntime().Storage).LoadSagaAsync(typeof(Ledger), typeof(Guid),
            _ledgers[name], CancellationToken.None);

    private async Task<SqliteConnection> openAsync()
    {
        var conn = new SqliteConnection(ConnectionString);
        await conn.OpenAsync();
        return conn;
    }

    private async Task executeAsync(string sql)
    {
        await using var conn = await openAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
