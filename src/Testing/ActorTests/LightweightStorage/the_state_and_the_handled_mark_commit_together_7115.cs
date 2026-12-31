using ActorTests.Backends;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Persistence.Durability;
using Wolverine.Persistence.Sagas;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;
using Wolverine.Transports;

namespace ActorTests.LightweightStorage;

// GH-7115. The lightweight saga tables save a saga's or an actor's state and mark the inbox row of the message handled in
// the same transaction, so the row is handled exactly when the state is saved, and sent in one batch where the provider
// can batch commands. In a namespace of its own: this is about the message store, not about the slot transports, so the
// every-slot-transport rule of GH-7095 does not apply. MySQL and Oracle run it in ActorTransportTests
public abstract class the_state_and_the_handled_mark_commit_together<TBackend> : IAsyncLifetime
    where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("handled_with_state_7115");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private IHost _host = null!;
    private readonly string theTab = $"tab-{Guid.NewGuid():N}"[..16];

    /// <summary>What the tables are qualified with in SQL. SQLite has the one schema, "main"</summary>
    protected virtual string SqlSchema => Schema;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();
                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<HandledWithStateTab>("handled_with_state_tabs");
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task saving_the_state_marks_the_inbox_row_handled()
    {
        await givenTheTabIsSavedAsync(1);
        var envelope = await receivedAsync();

        var context = contextFor(envelope);
        await using (var storage = await SagaSupport<string, HandledWithStateTab>.EnrollAndFetchSagaStorage(context))
        {
            var tab = (await storage.LoadAsync(theTab, Ct))!;
            tab.Total += 5;
            await storage.UpdateAsync(tab, Ct);
            await storage.SaveChangesAsync(Ct);
        }

        (await statusOfAsync(envelope)).ShouldBe(nameof(EnvelopeStatus.Handled));
        (await totalAsync()).ShouldBe(6);

        // So the receiver does not mark it again
        envelope.Status.ShouldBe(EnvelopeStatus.Handled);
    }

    [Fact]
    public async Task starting_a_saga_marks_the_inbox_row_handled()
    {
        var envelope = await receivedAsync();

        var context = contextFor(envelope);
        await using (var storage = await SagaSupport<string, HandledWithStateTab>.EnrollAndFetchSagaStorage(context))
        {
            await storage.InsertAsync(new HandledWithStateTab { Id = theTab, Total = 3 }, Ct);
            await storage.SaveChangesAsync(Ct);
        }

        (await statusOfAsync(envelope)).ShouldBe(nameof(EnvelopeStatus.Handled));
        (await totalAsync()).ShouldBe(3);
    }

    [Fact]
    public async Task a_stale_write_is_still_refused_and_leaves_the_inbox_row_alone()
    {
        await givenTheTabIsSavedAsync(1);

        // A copy of version 1, then another execution saves version 2
        HandledWithStateTab stale;
        await using (var storage = await SagaSupport<string, HandledWithStateTab>.EnrollAndFetchSagaStorage(new MessageContext(_host.GetRuntime())))
        {
            stale = (await storage.LoadAsync(theTab, Ct))!;
            var current = (await storage.LoadAsync(theTab, Ct))!;
            current.Total = 10;
            await storage.UpdateAsync(current, Ct);
            await storage.SaveChangesAsync(Ct);
        }

        var envelope = await receivedAsync();
        var context = contextFor(envelope);
        await using (var storage = await SagaSupport<string, HandledWithStateTab>.EnrollAndFetchSagaStorage(context))
        {
            stale.Total += 100;
            await Should.ThrowAsync<SagaConcurrencyException>(async () =>
            {
                await storage.UpdateAsync(stale, Ct);
                await storage.SaveChangesAsync(Ct);
            });
        }

        (await statusOfAsync(envelope)).ShouldBe(nameof(EnvelopeStatus.Incoming));
        (await totalAsync()).ShouldBe(10);
        envelope.Status.ShouldNotBe(EnvelopeStatus.Handled);
    }

    [Fact]
    public async Task a_message_that_is_not_committed_leaves_the_state_and_the_inbox_row_alone()
    {
        await givenTheTabIsSavedAsync(1);
        var envelope = await receivedAsync();

        var context = contextFor(envelope);
        await using (var storage = await SagaSupport<string, HandledWithStateTab>.EnrollAndFetchSagaStorage(context))
        {
            var tab = (await storage.LoadAsync(theTab, Ct))!;
            tab.Total += 5;
            await storage.UpdateAsync(tab, Ct);

            // The handler failed after the update: the storage is disposed without saving
        }

        (await statusOfAsync(envelope)).ShouldBe(nameof(EnvelopeStatus.Incoming));
        (await totalAsync()).ShouldBe(1);
    }

    [Fact]
    public async Task reading_the_saga_back_in_the_same_message_sees_what_it_wrote()
    {
        await givenTheTabIsSavedAsync(1);
        var envelope = await receivedAsync();

        var context = contextFor(envelope);
        await using (var storage = await SagaSupport<string, HandledWithStateTab>.EnrollAndFetchSagaStorage(context))
        {
            var tab = (await storage.LoadAsync(theTab, Ct))!;
            tab.Total = 7;
            await storage.UpdateAsync(tab, Ct);

            (await storage.LoadAsync(theTab, Ct))!.Total.ShouldBe(7);
            await storage.SaveChangesAsync(Ct);
        }

        (await statusOfAsync(envelope)).ShouldBe(nameof(EnvelopeStatus.Handled));
    }

    [Fact]
    public async Task completing_the_saga_marks_the_inbox_row_handled()
    {
        await givenTheTabIsSavedAsync(1);
        var envelope = await receivedAsync();

        var context = contextFor(envelope);
        await using (var storage = await SagaSupport<string, HandledWithStateTab>.EnrollAndFetchSagaStorage(context))
        {
            var tab = (await storage.LoadAsync(theTab, Ct))!;
            await storage.DeleteAsync(tab, Ct);
            await storage.SaveChangesAsync(Ct);
        }

        (await statusOfAsync(envelope)).ShouldBe(nameof(EnvelopeStatus.Handled));
        (await totalAsync()).ShouldBeNull();
    }

    private async Task givenTheTabIsSavedAsync(int total)
    {
        await using var storage = await SagaSupport<string, HandledWithStateTab>.EnrollAndFetchSagaStorage(new MessageContext(_host.GetRuntime()));
        await storage.InsertAsync(new HandledWithStateTab { Id = theTab, Total = total }, Ct);
        await storage.SaveChangesAsync(Ct);
    }

    // A message a durable listener stored in the inbox
    private async Task<Envelope> receivedAsync()
    {
        var envelope = new Envelope(new AddToHandledWithStateTab(theTab))
        {
            Destination = new Uri("local://handled-with-state"),
            ContentType = "application/json",
            Data = "{}"u8.ToArray(),
            MessageType = "add-to-tab",
            Status = EnvelopeStatus.Incoming,
            OwnerId = TransportConstants.AnyNode
        };

        await _host.GetRuntime().Storage.Inbox.StoreIncomingAsync(envelope);
        envelope.WasPersistedInInbox = true;
        return envelope;
    }

    private MessageContext contextFor(Envelope envelope)
    {
        var context = new MessageContext(_host.GetRuntime());
        context.ReadEnvelope(envelope, InvocationCallback.Instance);
        return context;
    }

    private async Task<string?> statusOfAsync(Envelope envelope) =>
        (await Backend.ScalarAsync($"select status from {SqlSchema}.wolverine_incoming_envelopes where id = @id",
            ("id", envelope.Id)))?.ToString();

    private Task<int?> totalAsync() =>
        Backend.ReadSagaMemberAsync(SqlSchema, "handled_with_state_tabs", theTab, nameof(HandledWithStateTab.Total));
}

public class the_state_and_the_handled_mark_commit_together_on_postgresql
    : the_state_and_the_handled_mark_commit_together<PostgresqlActors>;

public class the_state_and_the_handled_mark_commit_together_on_sqlserver
    : the_state_and_the_handled_mark_commit_together<SqlServerActors>;

public record AddToHandledWithStateTab([property: SagaIdentity] string TabId);

[WolverineIgnore]
public class HandledWithStateTab : Saga
{
    public string Id { get; set; } = null!;
    public int Total { get; set; }
}

// GH-7115. Through the whole pipeline: an actor on a PostgreSQL slot, whose message is moved into the inbox when the slot
// reads it. Triggers write down the transaction each write was made in
public class an_actors_state_and_its_handled_mark_are_one_transaction_on_postgresql : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private const string Schema = "handled_with_actor_7115";

    private IHost _host = null!;
    private readonly string theTab = $"tab-{Guid.NewGuid():N}"[..16];

    public async ValueTask InitializeAsync()
    {
        await Backend.DropSchemasAsync(Schema, $"{Schema}_queues");

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<HandledWithStateActor>();
                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<HandledWithStateActor>("handled_with_state_actors");
                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "tabs", 1)));
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await Backend.ExecuteAsync($"""
            create table {Schema}.writes (what text not null, tx bigint not null);

            create function {Schema}.write_down() returns trigger language plpgsql as $$
            begin
                insert into {Schema}.writes values (tg_argv[0], txid_current());
                return null;
            end $$;

            create trigger actor after insert or update on {Schema}.handled_with_state_actors
                for each row execute function {Schema}.write_down('actor');
            create trigger handled after update on {Schema}.wolverine_incoming_envelopes
                for each row when (new.status = 'Handled' and old.status <> 'Handled')
                execute function {Schema}.write_down('handled');
            """);
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task each_message_saves_the_actor_and_marks_its_inbox_row_in_one_transaction()
    {
        await sendAsync(new StartHandledWithStateActor(theTab));
        await sendAsync(new AddToHandledWithStateActor(theTab));
        await sendAsync(new AddToHandledWithStateActor(theTab));

        var writes = new List<(string What, long Tx)>();
        await using (var conn = await Backend.OpenConnectionAsync())
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = $"select what, tx from {Schema}.writes";
            await using var reader = await cmd.ExecuteReaderAsync(TestContext.Current.CancellationToken);
            while (await reader.ReadAsync(TestContext.Current.CancellationToken))
            {
                writes.Add((reader.GetString(0), reader.GetInt64(1)));
            }
        }

        var byTransaction = writes.GroupBy(x => x.Tx).Select(g => g.Select(x => x.What).OrderBy(x => x).ToArray()).ToArray();
        byTransaction.Length.ShouldBe(3);
        foreach (var transaction in byTransaction) transaction.ShouldBe(["actor", "handled"]);
    }

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds()).SendMessageAndWaitAsync(message);
}

public record StartHandledWithStateActor([property: SagaIdentity] string TabId);

public record AddToHandledWithStateActor([property: SagaIdentity] string TabId);

[WolverineIgnore]
[Actor("handled-with-state")]
public class HandledWithStateActor : Actor
{
    public string Id { get; set; } = null!;
    public int Count { get; set; }

    public static HandledWithStateActor Start(StartHandledWithStateActor command) => new() { Id = command.TabId };

    public void Handle(AddToHandledWithStateActor command) => Count++;
}
