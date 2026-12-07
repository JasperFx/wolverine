using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Shouldly;
using Weasel.Postgresql;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.Postgresql;
using Wolverine.RDBMS;
using Wolverine.Tracking;

namespace PostgresqlTests.Transport;

/// <summary>
/// GH-6268. On the actors branch, a message an actor's handler sent to its own PostgreSQL queue slot after an idle gap
/// was held in memory until host shutdown. These are the same shapes without actors: a handler running from a durable
/// PostgreSQL queue cascades, or sends, a message to a PostgreSQL queue, once, then again after an idle gap longer than
/// the queue's polling interval
/// </summary>
[Collection("Postgresql")]
public class Bug_6268_cascade_to_a_postgresql_queue_after_an_idle_gap
{
    private const string Schema = "gh6268";

    public enum Sending
    {
        Cascade,
        SendAsync
    }

    public enum Target
    {
        SameQueue,
        OtherQueue
    }

    public enum Listening
    {
        Durable,
        Buffered
    }

    private static async Task<IHost> startHostAsync(string queue, string other, Type[] handlers, Listening listening,
        bool autoApplyTransactions, bool routeStepToOther)
    {
        await using (var conn = new NpgsqlConnection(Servers.PostgresConnectionString))
        {
            await conn.OpenAsync();
            await conn.DropSchemaAsync(Schema);
            await conn.DropSchemaAsync($"{Schema}_queues");
        }

        var host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                // As the actors ran: solo, PostgreSQL persistence with the transport in its own schema, the queue's
                // default 5 second polling interval and no queue notifications
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery();
                foreach (var handler in handlers)
                {
                    opts.Discovery.IncludeType(handler);
                    if (handler.IsAssignableTo(typeof(Saga))) opts.AddSagaType(handler);
                }

                opts.PersistMessagesWithPostgresql(Servers.PostgresConnectionString, Schema)
                    .EnableMessageTransport(x =>
                        x.TransportSchemaName($"{Schema}_queues").AutoProvision().AutoPurgeOnStartup());

                if (autoApplyTransactions) opts.Policies.AutoApplyTransactions();

                opts.Policies.DisableConventionalLocalRouting();

                opts.PublishMessage<Gh6268Kick>().ToPostgresqlQueue(queue);
                opts.PublishMessage<Gh6268Start>().ToPostgresqlQueue(queue);
                opts.PublishMessage<Gh6268Step>().ToPostgresqlQueue(routeStepToOther ? other : queue);

                var listener = opts.ListenToPostgresqlQueue(queue);
                if (listening == Listening.Buffered) listener.BufferedInMemory();

                if (routeStepToOther)
                {
                    var otherListener = opts.ListenToPostgresqlQueue(other);
                    if (listening == Listening.Buffered) otherListener.BufferedInMemory();
                }
            }).StartAsync();

        await host.ResetResourceState();
        return host;
    }

    [Theory]
    [InlineData(Sending.Cascade, Target.SameQueue, Listening.Durable, false)]
    [InlineData(Sending.Cascade, Target.OtherQueue, Listening.Durable, false)]
    [InlineData(Sending.SendAsync, Target.SameQueue, Listening.Durable, false)]
    [InlineData(Sending.SendAsync, Target.OtherQueue, Listening.Durable, false)]
    [InlineData(Sending.Cascade, Target.SameQueue, Listening.Durable, true)]
    [InlineData(Sending.SendAsync, Target.SameQueue, Listening.Durable, true)]
    [InlineData(Sending.Cascade, Target.SameQueue, Listening.Buffered, false)]
    [InlineData(Sending.SendAsync, Target.OtherQueue, Listening.Buffered, false)]
    public async Task a_handler_sends_to_a_postgresql_queue_after_an_idle_gap(Sending sending, Target target,
        Listening listening, bool autoApplyTransactions)
    {
        Gh6268StepHandler.Received.Clear();

        var queue = "gh6268_kick";
        var other = "gh6268_other";
        var handler = sending == Sending.Cascade ? typeof(Gh6268CascadingHandler) : typeof(Gh6268SendingHandler);

        using var host = await startHostAsync(queue, other, [handler, typeof(Gh6268StepHandler)], listening,
            autoApplyTransactions, target == Target.OtherQueue);

        var id = Guid.NewGuid();
        await host.MessageBus().SendAsync(new Gh6268Kick(id, 1));
        await waitForAsync(() => Gh6268StepHandler.Received.ContainsKey((id, 1)), 20.Seconds(), "the first step");

        // An idle gap longer than the queue's polling interval
        await Task.Delay(7.Seconds(), TestContext.Current.CancellationToken);

        await host.MessageBus().SendAsync(new Gh6268Kick(id, 2));
        await waitForAsync(() => Gh6268StepHandler.Received.ContainsKey((id, 2)), 20.Seconds(),
            "the step sent after the idle gap");

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    // The closest shape to the actor without actors: a lightweight saga in the PostgreSQL message store, on a durable
    // PostgreSQL queue, sending itself a run of steps back to back, then one more after an idle gap
    [Fact]
    public async Task a_saga_sends_itself_a_step_after_an_idle_gap()
    {
        Gh6268Saga.Applied.Clear();

        var queue = "gh6268_saga";

        using var host = await startHostAsync(queue, queue, [typeof(Gh6268Saga)], Listening.Durable, false, false);

        var id = Guid.NewGuid();
        await host.MessageBus().SendAsync(new Gh6268Start(id, 3));
        await waitForAsync(() => Gh6268Saga.Applied.Count(x => x.Id == id) >= 3, 30.Seconds(), "the first steps");

        await Task.Delay(7.Seconds(), TestContext.Current.CancellationToken);

        await host.MessageBus().SendAsync(new Gh6268Kick(id, 2));
        await waitForAsync(() => Gh6268Saga.Applied.Count(x => x.Id == id) >= 4, 20.Seconds(),
            "the step the saga sent itself after the idle gap");

        await host.StopAsync(TestContext.Current.CancellationToken);
    }

    private static async Task waitForAsync(Func<bool> condition, TimeSpan timeout, string what)
    {
        var deadline = DateTimeOffset.UtcNow.Add(timeout);
        while (!condition())
        {
            if (DateTimeOffset.UtcNow > deadline)
            {
                throw new TimeoutException($"Timed out after {timeout} waiting for {what}");
            }

            await Task.Delay(100.Milliseconds());
        }
    }
}

public record Gh6268Kick(Guid Id, int Round);

public record Gh6268Step(Guid Id, int Round);

public record Gh6268Start(Guid Id, int Steps);

[WolverineIgnore]
public static class Gh6268CascadingHandler
{
    public static Gh6268Step Handle(Gh6268Kick kick) => new(kick.Id, kick.Round);
}

[WolverineIgnore]
public static class Gh6268SendingHandler
{
    public static ValueTask Handle(Gh6268Kick kick, IMessageBus bus) => bus.SendAsync(new Gh6268Step(kick.Id, kick.Round));
}

[WolverineIgnore]
public static class Gh6268StepHandler
{
    public static readonly ConcurrentDictionary<(Guid, int), bool> Received = new();

    public static void Handle(Gh6268Step step) => Received[(step.Id, step.Round)] = true;
}

[WolverineIgnore]
public class Gh6268Saga : Saga
{
    public static readonly ConcurrentQueue<(Guid Id, int Round)> Applied = new();

    public Guid Id { get; set; }
    public int Remaining { get; set; }

    public static (Gh6268Saga, Gh6268Step) Start(Gh6268Start start) =>
        (new Gh6268Saga { Id = start.Id, Remaining = start.Steps }, new Gh6268Step(start.Id, 0));

    public Gh6268Step Handle(Gh6268Kick kick)
    {
        Remaining++;
        return new Gh6268Step(Id, kick.Round);
    }

    public Gh6268Step? Handle(Gh6268Step step)
    {
        Applied.Enqueue((Id, step.Round));
        Remaining--;
        return Remaining > 0 ? new Gh6268Step(Id, step.Round + 1) : null;
    }
}
