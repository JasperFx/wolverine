using Bobcat;
using IntegrationTests;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.RDBMS;
using Wolverine.Tracking;

using ActorTests.Backends;

namespace ActorTests;

// GH-5632. "Keep until" retention for the registry rows of completed actors: kept for as long as the actor type says,
// then purged by the actor's own slot, while a declared actor's Completed row is never purged
public abstract class completed_actor_retention_5632<TBackend> : IAsyncLifetime where TBackend : IActorBackend, new()
{
    protected static readonly TBackend Backend = new();

    private static readonly string Schema = Backend.SchemaFor("actors_5632");

    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        LifecycleActor.Reset();

        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Durability.Mode = DurabilityMode.Solo;
                opts.Discovery.DisableConventionalDiscovery().IncludeType<LifecycleActor>();

                Backend.PersistMessages(opts, Schema);
                opts.AddSagaType<LifecycleActor>();


                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => Backend.UseSlots(opts, t, Schema, "retained", 1));
                    actors.PassivationPollingTime = 200.Milliseconds();
                    actors.ForActor<LifecycleActor>(x => x.KeepCompletedFor = 1.Seconds());
                });
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    private IActorRegistry theRegistry => _host.Services.GetRequiredService<IActorRegistry>();

    private Task sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports().Timeout(30.Seconds())
        .SendMessageAndWaitAsync(message);

    [Fact]
    public async Task a_completed_actor_is_kept_for_its_retention_and_then_purged()
    {
        var name = "run-" + Guid.NewGuid().ToString("N");
        var actor = new Uri($"actor://lifecycle/{name}");

        await sendAsync(new StartLifecycle(name));
        await sendAsync(new FinishLifecycle(name));

        var completed = await theRegistry.FindAsync(actor, TestContext.Current.CancellationToken);
        completed!.Record.Status.ShouldBe(ActorStatus.Completed);
        completed.Record.KeepUntil.ShouldNotBeNull();

        await Poll.UntilAsync(async () => await theRegistry.FindAsync(actor) == null, 15.Seconds());
    }

    [Fact]
    public async Task a_declared_actors_completed_row_is_never_purged()
    {
        var name = "declared-" + Guid.NewGuid().ToString("N");
        var actor = new Uri($"actor://lifecycle/{name}");

        // As a declaration at startup would
        var runtime = _host.GetRuntime();
        var type = runtime.ActorRuntime()!.TypeForAlias("lifecycle")!;
        var identity = actor.ToString();
        await runtime.ActorRuntime()!.Store.DeclareAsync(
            type.RecordFor(identity, name, null, DateTimeOffset.UtcNow) with { Declared = true },
            TestContext.Current.CancellationToken);

        await sendAsync(new StartLifecycle(name));
        await sendAsync(new FinishLifecycle(name));

        (await theRegistry.FindAsync(actor, TestContext.Current.CancellationToken))!.Record.Status
            .ShouldBe(ActorStatus.Completed);

        // Well past the retention, and many purges later
        (await SpecAssert.ContinuallyAsync(async () => await theRegistry.FindAsync(actor, TestContext.Current.CancellationToken) != null, 2.Seconds(), 250.Milliseconds(), cancellation: TestContext.Current.CancellationToken)).ShouldBeTrue("theRegistry.FindAsync(actor) stays not null for 2.Seconds()");

        var row = await theRegistry.FindAsync(actor, TestContext.Current.CancellationToken);
        row.ShouldNotBeNull();
        row.Record.Declared.ShouldBeTrue();
        row.Record.Status.ShouldBe(ActorStatus.Completed);
    }
}

// The backends this specification runs on
public class completed_actor_retention_5632_on_postgresql : completed_actor_retention_5632<PostgresqlActors>;

public class completed_actor_retention_5632_on_sqlserver : completed_actor_retention_5632<SqlServerActors>;

public class completed_actor_retention_5632_on_rabbitmq : completed_actor_retention_5632<RabbitMqActors>;
