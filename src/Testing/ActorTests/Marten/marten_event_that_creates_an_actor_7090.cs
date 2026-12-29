using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.ErrorHandling;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Tracking;

namespace ActorTests.Marten;

// GH-7090. An event-sourced actor's state is a fold of its stream, the event that created it included. Since GH-7072 the
// slot kept the empty instance a StartOrHandle (or an instance Start) ran on as if it were the actor at version 1, so
// every later message ran against a state without the first event
public abstract class marten_event_that_creates_an_actor_7090(bool reloadOnEveryMessage) : IAsyncLifetime
{
    private readonly string _schema = reloadOnEveryMessage ? "marten_7090_reload" : "marten_7090";

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<MartenTallyActor>();
                opts.OnException<MartenTallyException>().RetryTimes(3);
                opts.Durability.Mode = DurabilityMode.Solo;

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = _schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{_schema}_queues");

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues($"{_schema}_slots", 2));
                    actors.ReloadOnEveryMessage = reloadOnEveryMessage;
                });

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task<ITrackedSession> sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports()
        .DoNotAssertOnExceptionsDetected().Timeout(30.Seconds()).SendMessageAndWaitAsync(message);

    // The stored snapshot, a fold of the stream's events made here, and what every handler run saw must all agree
    private async Task assertTallyAsync(Guid id, string label, params int[] seenByEachHandler)
    {
        var token = TestContext.Current.CancellationToken;
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession();

        var expected = new MartenTallyActor();
        foreach (var e in await session.Events.FetchStreamAsync(id, token: token))
        {
            if (e.Data is MartenTallyOpened opened) expected.Apply(opened);
            if (e.Data is MartenTallied tallied) expected.Apply(tallied);
        }

        var snapshot = (await session.LoadAsync<MartenTallyActor>(id, token)).ShouldNotBeNull();
        snapshot.Count.ShouldBe(expected.Count);
        snapshot.Label.ShouldBe(expected.Label);
        snapshot.Label.ShouldBe(label);

        MartenTallyActor.Seen[id].ShouldBe(seenByEachHandler);
    }

    // The issue's own case: the event of the message that creates the actor counts like every later one
    [Fact]
    public async Task start_or_handle_keeps_the_event_that_created_the_actor()
    {
        var id = Guid.NewGuid();
        for (var i = 0; i < 3; i++) await sendAsync(new MartenTally(id));

        await assertTallyAsync(id, "", 0, 1, 2);
    }

    [Fact]
    public async Task a_static_start_keeps_the_data_of_its_event()
    {
        var id = Guid.NewGuid();
        await sendAsync(new MartenOpenTally(id, "static", 5));
        for (var i = 0; i < 2; i++) await sendAsync(new MartenTally(id));

        await assertTallyAsync(id, "static", 5, 6);
    }

    [Fact]
    public async Task an_instance_start_keeps_the_data_of_its_event()
    {
        var id = Guid.NewGuid();
        await sendAsync(new MartenOpenTallyOnTheInstance(id, "instance", 5));
        for (var i = 0; i < 2; i++) await sendAsync(new MartenTally(id));

        await assertTallyAsync(id, "instance", 5, 6);
    }

    [Fact]
    public async Task a_creating_message_that_fails_and_is_retried()
    {
        var id = Guid.NewGuid();
        await sendAsync(new MartenTally(id, Guid.NewGuid()));
        for (var i = 0; i < 2; i++) await sendAsync(new MartenTally(id));

        await assertTallyAsync(id, "", 0, 0, 1, 2);
    }

    [Fact]
    public async Task a_later_message_that_fails_and_is_retried()
    {
        var id = Guid.NewGuid();
        await sendAsync(new MartenTally(id));
        await sendAsync(new MartenTally(id, Guid.NewGuid()));
        await sendAsync(new MartenTally(id));

        await assertTallyAsync(id, "", 0, 1, 1, 2);
    }

    [Fact]
    public async Task passivated_and_loaded_again_after_its_second_message()
    {
        var id = Guid.NewGuid();
        await sendAsync(new MartenTally(id));
        await sendAsync(new MartenTally(id));

        await _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds()).ExecuteAndWaitAsync(
            (Func<IMessageContext, Task>)(async _ => (await _host.Services.GetRequiredService<IActorRegistry>()
                .PassivateAsync(new Uri($"actor://marten-tally/{id}"))).Outcome.ShouldBe(ActorControlOutcome.Accepted)));

        await sendAsync(new MartenTally(id));

        await assertTallyAsync(id, "", 0, 1, 2);
    }
}

public class marten_event_that_creates_an_actor_7090_kept_in_memory() : marten_event_that_creates_an_actor_7090(false);

// GH-6949: nothing is kept between messages, so every message loads the actor
public class marten_event_that_creates_an_actor_7090_reloaded_for_every_message() : marten_event_that_creates_an_actor_7090(true);

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("marten-tally")]
public class MartenTallyActor : EventSourcedActor
{
    // The count each run of a tally's handler saw, failed runs included
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<int>> Seen = new();

    private static readonly ConcurrentDictionary<Guid, bool> _failed = new();

    public Guid Id { get; set; }
    public int Count { get; set; }
    public string Label { get; set; } = "";

    public MartenTallied StartOrHandle(MartenTally command)
    {
        Seen.GetOrAdd(command.Id, _ => new ConcurrentQueue<int>()).Enqueue(Count);
        if (command.FailOnce is { } key && _failed.TryAdd(key, true)) throw new MartenTallyException();

        return new MartenTallied(command.Id);
    }

    public static MartenTallyOpened Start(MartenOpenTally command) => new(command.Id, command.Label, command.Count);

    public MartenTallyOpened Start(MartenOpenTallyOnTheInstance command) => new(command.Id, command.Label, command.Count);

    public void Apply(MartenTallyOpened e)
    {
        Id = e.Id;
        Label = e.Label;
        Count = e.Count;
    }

    public void Apply(MartenTallied e)
    {
        Id = e.Id;
        Count++;
    }
}

public record MartenTally(Guid Id, Guid? FailOnce = null);

public record MartenOpenTally(Guid Id, string Label, int Count);

public record MartenOpenTallyOnTheInstance(Guid Id, string Label, int Count);

public record MartenTallied(Guid Id);

public record MartenTallyOpened(Guid Id, string Label, int Count);

public class MartenTallyException : Exception;
