using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using IntegrationTests;
using JasperFx;
using JasperFx.Core;
using JasperFx.Resources;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Marten;
using Wolverine.Postgresql;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests.Marten;

// GH-6255. Actors stored as Marten documents: the document must implement IRevisioned, the copy is kept in memory
// between messages, and Marten's revision check fences a stale copy
public abstract class marten_document_actors_6255<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();
    private static readonly string Schema = Backend.SchemaFor("marten_actors_6255");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        TallyActor.Instances.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<TallyActor>();

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = Schema;
                }).IntegrateWithWolverine(x => x.TransportSchemaName = $"{Schema}_queues");

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "tallies", 2)));

                opts.Services.AddResourceSetupOnStartup();
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    private async Task<TallyActor> loadAsync(Guid id)
    {
        var store = _host.Services.GetRequiredService<IDocumentStore>();
        await using var session = store.QuerySession();
        return (await session.LoadAsync<TallyActor>(id))!;
    }

    [Fact]
    public async Task the_document_is_kept_in_memory_and_saved_on_every_message()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartTally(id));
        for (var i = 0; i < 4; i++) await sendAsync(new AddToTally(id, 1));

        TallyActor.Instances[id].Skip(1).Distinct().Count().ShouldBe(1);

        var stored = await loadAsync(id);
        stored.Total.ShouldBe(4);
        stored.Version.ShouldBe(5);
    }

    [Fact]
    public async Task a_stale_copy_fails_the_revision_check_and_the_actor_reloads()
    {
        var id = Guid.NewGuid();
        await sendAsync(new StartTally(id));
        await sendAsync(new AddToTally(id, 1));

        // Written outside the actor's mailbox: the slot's copy is now one revision behind
        await _host.MessageBus().InvokeAsync(new AddToTally(id, 10), TestContext.Current.CancellationToken);
        (await loadAsync(id)).Total.ShouldBe(11);

        await sendAsync(new AddToTally(id, 100));

        var stored = await loadAsync(id);
        stored.Total.ShouldBe(111);
    }
}

public class marten_actor_without_a_revision_is_refused_6255
{
    [Fact]
    public async Task startup_names_irevisioned()
    {
        var ex = await Should.ThrowAsync<InvalidActorException>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Durability.Mode = DurabilityMode.Solo;
                    opts.Discovery.DisableConventionalDiscovery().IncludeType<UnrevisionedActor>();

                    opts.Services.AddMarten(m =>
                    {
                        m.DisableNpgsqlLogging = true;
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "marten_actors_6255";
                    }).IntegrateWithWolverine(x => x.TransportSchemaName = "marten_actors_6255_queues");

                    opts.UseActors(actors => actors.GlobalPartitioned(t => new PostgresqlActors().UseSlots(opts, t, "marten_actors_6255", "unrevisioned", 1)));
                }).StartAsync();
        });

        ex.Message.ShouldContain("IRevisioned");
    }

    [Fact]
    public async Task actor_types_without_use_actors_are_refused()
    {
        var ex = await Should.ThrowAsync<InvalidActorException>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Durability.Mode = DurabilityMode.Solo;
                    opts.Discovery.DisableConventionalDiscovery().IncludeType<TallyActor>();

                    opts.Services.AddMarten(m =>
                    {
                        m.DisableNpgsqlLogging = true;
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "marten_actors_6255";
                    }).IntegrateWithWolverine();
                }).StartAsync();
        });

        ex.Message.ShouldContain("UseActors");
    }

    [Fact]
    public async Task actors_are_refused_in_mediator_only_mode()
    {
        var ex = await Should.ThrowAsync<InvalidActorException>(async () =>
        {
            using var host = await Host.CreateDefaultBuilder()
                .UseWolverine(opts =>
                {
                    opts.Durability.Mode = DurabilityMode.MediatorOnly;
                    opts.Discovery.DisableConventionalDiscovery().IncludeType<TallyActor>();

                    opts.Services.AddMarten(m =>
                    {
                        m.DisableNpgsqlLogging = true;
                        m.Connection(Servers.PostgresConnectionString);
                        m.DatabaseSchemaName = "marten_actors_6255";
                    }).IntegrateWithWolverine(x => x.TransportSchemaName = "marten_actors_6255_queues");

                    opts.UseActors(actors => actors.GlobalPartitioned(t => new PostgresqlActors().UseSlots(opts, t, "marten_actors_6255", "mediator", 1)));
                }).StartAsync();
        });

        ex.Message.ShouldContain("MediatorOnly");
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("tally")]
public class TallyActor : Actor, IRevisioned
{
    public static readonly ConcurrentDictionary<Guid, List<int>> Instances = new();

    public Guid Id { get; set; }
    public int Total { get; set; }

    public static TallyActor Start(StartTally command) => new() { Id = command.Id };

    public void Handle(AddToTally command)
    {
        Total += command.Amount;
        Instances.GetOrAdd(Id, _ => new List<int>()).Add(RuntimeHelpers.GetHashCode(this));
    }
}

public record StartTally(Guid Id);

public record AddToTally(Guid Id, int Amount);

[WolverineIgnore]
[Actor("unrevisioned")]
public class UnrevisionedActor : Actor
{
    public Guid Id { get; set; }

    public static UnrevisionedActor Start(StartUnrevisioned command) => new() { Id = command.Id };
}

public record StartUnrevisioned(Guid Id);

// The backends this specification runs on
public class marten_document_actors_6255_on_postgresql : marten_document_actors_6255<PostgresqlActors>;

public class marten_document_actors_6255_on_rabbitmq : marten_document_actors_6255<RabbitMqActors>;
