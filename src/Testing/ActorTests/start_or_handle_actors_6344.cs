using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Runtime;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-6344. Activate on first message: StartOrHandle creates the actor and registers it the first time a message reaches
// it, and the next message reaches the same actor, kept in memory
public abstract class start_or_handle_actors_6344<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6344");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        VisitorActor.Instances.Clear();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<VisitorActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<VisitorActor>();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "visitors", 2)));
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

    [Fact]
    public async Task the_first_message_creates_and_registers_the_actor_and_the_next_reaches_the_same_one()
    {
        var id = Guid.NewGuid();
        var actor = new Uri($"actor://visitor/{id}");
        var registry = _host.Services.GetRequiredService<IActorRegistry>();

        (await registry.FindAsync(actor, TestContext.Current.CancellationToken)).ShouldBeNull();

        // Nothing started it: the first message does
        await sendAsync(new Visit(id));

        var snapshot = await registry.FindAsync(actor, TestContext.Current.CancellationToken);
        snapshot.ShouldNotBeNull();
        snapshot.Record.Status.ShouldBe(ActorStatus.Active);
        snapshot.LoadedOnThisNode.ShouldBeTrue();

        await sendAsync(new Visit(id));

        // The same in-memory actor, which saw both visits
        var instances = VisitorActor.Instances[id];
        instances.Count.ShouldBe(2);
        instances.Select(x => x.Instance).Distinct().Count().ShouldBe(1);
        instances.Last().Visits.ShouldBe(2);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("visitor")]
public class VisitorActor : Actor
{
    public Guid Id { get; set; }
    public int Visits { get; set; }

    // Called whether or not the actor exists yet: the first Visit for an id creates the actor, like an Orleans grain
    // that exists the moment something calls it, and every later Visit reaches the copy kept in memory
    public void StartOrHandle(Visit visit)
    {
        Id = visit.Id;
        Visits++;

        Instances.GetOrAdd(Id, _ => []).Add((RuntimeHelpers.GetHashCode(this), Visits));
    }

    public static readonly ConcurrentDictionary<Guid, List<(int Instance, int Visits)>> Instances = new();
}

public record Visit(Guid Id);

// The backends this specification runs on
public class start_or_handle_actors_6344_on_postgresql : start_or_handle_actors_6344<PostgresqlActors>;

public class start_or_handle_actors_6344_on_sqlserver : start_or_handle_actors_6344<SqlServerActors>;
