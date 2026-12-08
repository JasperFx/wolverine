using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.ErrorHandling;
using JasperFx;
using Wolverine.Tracking;

namespace ActorTests;

// SPIKE GH-5669. Parent and child links on PostgreSQL: a parent ACTOR with child actors (slots, mailboxes, the registry),
// and a plain parent saga with plain child sagas on the lightweight saga tables. Nothing in the schema changes: the links
// ride in each saga's JSON body
public class child_sagas_5669_on_postgresql : IAsyncLifetime
{
    private const string Schema = "child_sagas_5669";
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        Batches.Finished.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<BatchActor>().IncludeType<ItemActor>()
                    .IncludeType<PlainBatch>().IncludeType<PlainItem>()
                    .IncludeType(typeof(Batches));

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                    .EnableMessageTransport(x => x.TransportSchemaName($"{Schema}_queues").AutoProvision().AutoPurgeOnStartup());

                opts.AddSagaType<BatchActor>();
                opts.AddSagaType<ItemActor>();
                opts.AddSagaType<PlainBatch>();
                opts.AddSagaType<PlainItem>();

                opts.UseActors(actors =>
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("children", 2)));

                // Fan-in for the plain parent: reports race each other on the lightweight tables' version check
                opts.OnException<ConcurrencyException>().RetryWithCooldown(50.Milliseconds(), 100.Milliseconds(), 250.Milliseconds());
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<ITrackedSession> send(object message) => _host.TrackActivity().IncludeExternalTransports()
        .DoNotAssertOnExceptionsDetected().Timeout(60.Seconds()).SendMessageAndWaitAsync(message);

    [Fact]
    public async Task a_parent_actor_hears_from_its_child_actors()
    {
        var batch = "batch-" + Guid.NewGuid().ToString("N");
        var items = new[] { "a", "b", "c" }.Select(x => $"{batch}-{x}").ToArray();

        await send(new StartBatch(batch, items));
        await send(new FinishItem(items[0], true));
        await send(new FinishItem(items[1], false));
        await send(new FinishItem(items[2], true));

        await Poll.UntilAsync(() => Task.FromResult(Batches.Finished.ContainsKey(batch)), 15.Seconds());
        var finished = Batches.Finished[batch];
        finished.Done.Order().ShouldBe(new[] { items[0], items[2] });
        finished.Failed.ShouldBe([items[1]]);
    }

    [Fact]
    public async Task a_plain_parent_saga_on_the_lightweight_tables_hears_from_its_children_at_once()
    {
        var batch = Guid.NewGuid();
        var items = Enumerable.Range(0, 5).Select(_ => Guid.NewGuid()).ToArray();

        await send(new StartPlainBatch(batch, items));

        // Every child finishes at the same moment: fan-in on the parent
        await Task.WhenAll(items.Select((x, i) => _host.MessageBus().SendAsync(new FinishPlainItem(x, i != 2)).AsTask()).ToArray());

        await Poll.UntilAsync(() => Task.FromResult(Batches.Finished.ContainsKey(batch.ToString())), 30.Seconds());
        var finished = Batches.Finished[batch.ToString()];
        finished.Done.Length.ShouldBe(4);
        finished.Failed.ShouldBe([items[2].ToString()]);
    }
}

public record BatchFinished(string Id, string[] Done, string[] Failed);

public static class Batches
{
    public static readonly ConcurrentDictionary<string, BatchFinished> Finished = new();

    public static void Handle(BatchFinished finished) => Finished[finished.Id] = finished;
}

// ---- Actors ----

public record StartBatch(string BatchActorId, string[] Items);
public record StartItem(string ItemActorId);
public record FinishItem(string ItemActorId, bool Ok);

[Actor("batch-5669")]
public class BatchActor : Actor
{
    public string Id { get; set; } = null!;
    public List<string> Done { get; set; } = [];
    public List<string> Failed { get; set; } = [];

    public static (BatchActor, OutgoingMessages) Start(StartBatch command)
    {
        var batch = new BatchActor { Id = command.BatchActorId };
        var children = new OutgoingMessages();
        children.AddRange(command.Items.Select(x => batch.StartChild<ItemActor>(new StartItem(x))));
        return (batch, children);
    }

    public BatchFinished? Handle(ChildSagaCompleted<ItemActor> child)
    {
        Done.Add(child.ChildId);
        return finishWhenAllAreBack();
    }

    public BatchFinished? Handle(ChildSagaFailed<ItemActor> child)
    {
        Failed.Add(child.ChildId);
        return finishWhenAllAreBack();
    }

    private BatchFinished? finishWhenAllAreBack()
    {
        if (HasRunningChildren()) return null;
        MarkCompleted();
        return new BatchFinished(Id, [..Done], [..Failed]);
    }
}

[Actor("item-5669")]
public class ItemActor : Actor
{
    public string Id { get; set; } = null!;

    public static ItemActor Start(StartItem command) => new() { Id = command.ItemActorId };

    public void Handle(FinishItem command)
    {
        if (command.Ok) MarkCompleted();
        else MarkFailed("Not ok");
    }
}

// ---- Plain sagas on the lightweight tables ----

public record StartPlainBatch(Guid PlainBatchId, Guid[] Items);
public record StartPlainItem(Guid PlainItemId);
public record FinishPlainItem(Guid PlainItemId, bool Ok);

public class PlainBatch : Saga
{
    public Guid Id { get; set; }
    public List<string> Done { get; set; } = [];
    public List<string> Failed { get; set; } = [];

    public static (PlainBatch, OutgoingMessages) Start(StartPlainBatch command)
    {
        var batch = new PlainBatch { Id = command.PlainBatchId };
        var children = new OutgoingMessages();
        children.AddRange(command.Items.Select(x => batch.StartChild<PlainItem>(new StartPlainItem(x))));
        return (batch, children);
    }

    public BatchFinished? Handle(ChildSagaCompleted<PlainItem> child)
    {
        Done.Add(child.ChildId);
        return finishWhenAllAreBack();
    }

    public BatchFinished? Handle(ChildSagaFailed<PlainItem> child)
    {
        Failed.Add(child.ChildId);
        return finishWhenAllAreBack();
    }

    private BatchFinished? finishWhenAllAreBack()
    {
        if (HasRunningChildren()) return null;
        MarkCompleted();
        return new BatchFinished(Id.ToString(), [..Done], [..Failed]);
    }
}

public class PlainItem : Saga
{
    public Guid Id { get; set; }

    public static PlainItem Start(StartPlainItem command) => new() { Id = command.PlainItemId };

    public void Handle(FinishPlainItem command)
    {
        if (command.Ok) MarkCompleted();
        else MarkFailed("Not ok");
    }
}
