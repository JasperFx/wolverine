using System.Collections.Concurrent;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Attributes;
using Wolverine.RDBMS;
using Wolverine.Actors;
using Wolverine.ErrorHandling;
using Wolverine.Runtime;

using ActorTests.Backends;

namespace ActorTests;

// GH-6345. An actor that handles Fault<T> asks for the fault of every T it sends, exactly like any saga, so it is told
// when that message is dead-lettered even with fault events turned off
public abstract class actor_fault_replies_6345<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_6345");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        RiskyParentActor.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery()
                    .IncludeType<RiskyParentActor>()
                    .IncludeType<RiskyWorkHandler>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<RiskyParentActor>();

                // Deliberately no opts.PublishFaultEvents()
                opts.Policies.OnException<RiskyWorkException>().MoveToErrorQueue();

                opts.UseActors(actors => actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "faults", 2)));
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    [Fact]
    public async Task the_actor_gets_the_fault_of_a_message_it_sent_without_fault_events()
    {
        var id = Guid.NewGuid();
        await _host.MessageBus().SendAsync(new StartRiskyParent(id), new DeliveryOptions());

        await Poll.UntilAsync(() => RiskyParentActor.Faults.ContainsKey(id), 30.Seconds());

        RiskyParentActor.Faults[id].ShouldBe(1);
        RiskyParentActor.FaultedWork[id].ShouldBe("explode");
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("risky-parent")]
public class RiskyParentActor : Actor
{
    public static readonly ConcurrentDictionary<Guid, int> Faults = new();
    public static readonly ConcurrentDictionary<Guid, string> FaultedWork = new();

    public static void Reset()
    {
        Faults.Clear();
        FaultedWork.Clear();
    }

    public Guid Id { get; set; }

    public static (RiskyParentActor, RiskyWork) Start(StartRiskyParent command) =>
        (new RiskyParentActor { Id = command.Id }, new RiskyWork("explode"));

    // Called with the fault of the RiskyWork this actor sent, once it is dead-lettered
    public void Handle(Fault<RiskyWork> fault)
    {
        Faults.AddOrUpdate(Id, 1, (_, n) => n + 1);
        FaultedWork[Id] = fault.Message.Name;
    }
}

public record StartRiskyParent(Guid Id);

// Handled by a plain handler, not by the actor
public record RiskyWork(string Name);

public class RiskyWorkException : Exception;

public class RiskyWorkHandler
{
    public void Handle(RiskyWork work) => throw new RiskyWorkException();
}

// The backends this specification runs on
public class actor_fault_replies_6345_on_postgresql : actor_fault_replies_6345<PostgresqlActors>;

public class actor_fault_replies_6345_on_sqlserver : actor_fault_replies_6345<SqlServerActors>;
