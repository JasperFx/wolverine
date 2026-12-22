using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Marten;
using Wolverine.Persistence.Sagas;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests.Marten;

// GH-6898. The same lost race four times over: another session writes first, so the commit fails its version check.
// OnCommitFailed ran on an ordinary handler, but was dropped on a saga, an event-sourced saga and an event-sourced
// actor, whose commits are generated inside the saga's own branches, and the message ended as a dead letter
public class on_commit_failed_on_sagas_and_actors_6898 : IAsyncLifetime
{
    private static readonly PostgresqlActors Backend = new();
    private const string Schema = "actors_6898";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        CommitRace.Compensated.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType(typeof(OpenRaceOrderHandler))
                    .IncludeType(typeof(ShipRaceOrderHandler))
                    .IncludeType<RaceParcel>()
                    .IncludeType<RaceTrip>()
                    .IncludeType<RaceDriver>();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "drivers", 2)));

                opts.Policies.AutoApplyTransactions();
                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public Task it_runs_on_an_ordinary_handler()
        => loseTheRaceAsync("ordinary handler", id => new OpenRaceOrder(id), id => new ShipRaceOrder(id));

    [Fact]
    public Task it_runs_on_a_document_saga()
        => loseTheRaceAsync("document saga", id => new StartRaceParcel(id), id => new DeliverRaceParcel(id));

    [Fact]
    public Task it_runs_on_an_event_sourced_saga()
        => loseTheRaceAsync("event-sourced saga", id => new StartRaceTrip(id), id => new EndRaceTrip(id));

    [Fact]
    public Task it_runs_on_an_event_sourced_actor()
        => loseTheRaceAsync("event-sourced actor", id => new StartRaceShift(id), id => new EndRaceShift(id));

    private async Task loseTheRaceAsync(string shape, Func<Guid, object> start, Func<Guid, object> lose)
    {
        var id = Guid.NewGuid();
        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(start(id));

        var session = await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
            .DoNotAssertOnExceptionsDetected().SendMessageAndWaitAsync(lose(id));

        // OnCommitFailed handled the failed commit, so the message is complete rather than a dead letter
        CommitRace.Compensated.ShouldContain(shape);
        session.MovedToErrorQueue.Envelopes().ShouldBeEmpty();
    }
}

public static class CommitRace
{
    // The shapes whose OnCommitFailed ran
    public static readonly ConcurrentQueue<string> Compensated = new();

    public static async Task LoseAsync(IDocumentStore store, Guid id)
    {
        await using var other = store.LightweightSession();
        other.Events.Append(id, new RaceOutsideEvent());
        await other.SaveChangesAsync();
    }
}

public record RaceOutsideEvent;

// 1. An ordinary aggregate handler, the comparison
public record OpenRaceOrder(Guid RaceOrderId);
public record ShipRaceOrder(Guid RaceOrderId);
public record RaceOrderOpened;
public record RaceOrderShipped;

public class RaceOrder
{
    public Guid Id { get; set; }
    public void Apply(RaceOrderOpened e) { }
    public void Apply(RaceOrderShipped e) { }
    public void Apply(RaceOutsideEvent e) { }
}

public static class OpenRaceOrderHandler
{
    public static void Handle(OpenRaceOrder command, IDocumentSession session) =>
        session.Events.StartStream<RaceOrder>(command.RaceOrderId, new RaceOrderOpened());
}

public static class ShipRaceOrderHandler
{
    public static async Task<RaceOrderShipped> Handle(ShipRaceOrder command, [WriteAggregate] RaceOrder order,
        IDocumentStore store)
    {
        await CommitRace.LoseAsync(store, command.RaceOrderId);
        return new RaceOrderShipped();
    }

    public static void OnCommitFailed(Exception e) => CommitRace.Compensated.Enqueue("ordinary handler");
}

// 2. A saga stored as a document, with its version checked
public record StartRaceParcel(Guid Id);
public record DeliverRaceParcel(Guid Id);

#region sample_on_commit_failed_on_a_saga

public class RaceParcel : Saga, IRevisioned
{
    public Guid Id { get; set; }
    public int Attempts { get; set; }

    public static RaceParcel Start(StartRaceParcel command) => new() { Id = command.Id };

    public async Task Handle(DeliverRaceParcel command, IDocumentStore store)
    {
        Attempts++;

        // Another session saves the parcel first, so this message's save fails its revision check
        await using var other = store.LightweightSession();
        var copy = await other.LoadAsync<RaceParcel>(command.Id);
        copy!.Attempts += 100;
        other.UpdateRevision(copy, copy.Version + 1);
        await other.SaveChangesAsync();
    }

    // Runs when saving the saga fails, as it does on an ordinary handler
    public static void OnCommitFailed(ConcurrencyException e) => CommitRace.Compensated.Enqueue("document saga");
}

#endregion

// 3. An event-sourced saga
public record StartRaceTrip(Guid Id);
public record EndRaceTrip(Guid Id);
public record RaceTripStarted(Guid Id);
public record RaceTripEnded;

public class RaceTrip : EventSourcedSaga
{
    public Guid Id { get; set; }

    public static RaceTripStarted Start(StartRaceTrip command) => new(command.Id);

    public async Task<RaceTripEnded> Handle(EndRaceTrip command, IDocumentStore store)
    {
        await CommitRace.LoseAsync(store, command.Id);
        return new RaceTripEnded();
    }

    public static void OnCommitFailed(Exception e) => CommitRace.Compensated.Enqueue("event-sourced saga");

    public void Apply(RaceTripStarted e) => Id = e.Id;
    public void Apply(RaceTripEnded e) { }
    public void Apply(RaceOutsideEvent e) { }
}

// 4. An event-sourced actor
public record StartRaceShift(Guid Id);
public record EndRaceShift(Guid Id);
public record RaceShiftStarted(Guid Id);
public record RaceShiftEnded;

[Actor("race-driver")]
public class RaceDriver : EventSourcedActor
{
    public Guid Id { get; set; }

    public static RaceShiftStarted Start(StartRaceShift command) => new(command.Id);

    public async Task<RaceShiftEnded> Handle(EndRaceShift command, IDocumentStore store)
    {
        await CommitRace.LoseAsync(store, command.Id);
        return new RaceShiftEnded();
    }

    public static void OnCommitFailed(Exception e) => CommitRace.Compensated.Enqueue("event-sourced actor");

    public void Apply(RaceShiftStarted e) => Id = e.Id;
    public void Apply(RaceShiftEnded e) { }
    public void Apply(RaceOutsideEvent e) { }
}
