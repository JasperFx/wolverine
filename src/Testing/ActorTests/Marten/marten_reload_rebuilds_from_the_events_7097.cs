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

// GH-7097. ReloadOnEveryMessage rebuilds an event-sourced actor from its events, not from the inline snapshot: the
// snapshot can hold a member a handler set without an event, which is the mistake the switch is there to catch
public class marten_reload_rebuilds_from_the_events_7097 : IAsyncLifetime
{
    private IHost _host = null!;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<MartenPosterActor>();
                opts.OnException<MartenPosterException>().RetryTimes(3);

                opts.Durability.Mode = DurabilityMode.Solo;

                opts.Services.AddMarten(m =>
                {
                    m.DisableNpgsqlLogging = true;
                    m.Connection(Servers.PostgresConnectionString);
                    m.DatabaseSchemaName = "marten_7097";
                }).IntegrateWithWolverine(x => x.TransportSchemaName = "marten_7097_queues");

                opts.UseActors(actors =>
                {
                    actors.GlobalPartitioned(t => t.UseShardedPostgresqlQueues("marten_7097_slots", 2));
                    actors.ReloadOnEveryMessage = true;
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
        .Timeout(30.Seconds()).SendMessageAndWaitAsync(message);

    [Fact]
    public async Task a_member_set_without_an_event_is_lost_by_the_next_message()
    {
        var id = Guid.NewGuid();
        await sendAsync(new PrintMartenPoster(id, "Hamlet"));
        await sendAsync(new ScribbleMartenPoster(id, "sold out"));
        await sendAsync(new ReadMartenPoster(id));
        await sendAsync(new ReadMartenPoster(id));

        // The title came from an event, and the scribble did not
        MartenPosterActor.Read[id].ShouldBe(["Hamlet, ", "Hamlet, "]);
    }

    [Fact]
    public async Task a_retry_rebuilds_the_actor_again()
    {
        var id = Guid.NewGuid();
        await sendAsync(new PrintMartenPoster(id, "Hamlet"));
        await sendAsync(new ScribbleMartenPoster(id, "sold out"));
        await _host.TrackActivity().IncludeExternalTransports().DoNotAssertOnExceptionsDetected().Timeout(30.Seconds())
            .SendMessageAndWaitAsync(new ReadMartenPoster(id, Guid.NewGuid()));

        MartenPosterActor.Read[id].ShouldBe(["Hamlet, ", "Hamlet, "]);
    }

    // InvokeAsync() runs the message inline, outside the actor's mailbox
    [Fact]
    public async Task a_message_invoked_outside_the_mailbox_runs_against_the_rebuilt_actor_too()
    {
        var id = Guid.NewGuid();
        await sendAsync(new PrintMartenPoster(id, "Hamlet"));
        await sendAsync(new ScribbleMartenPoster(id, "sold out"));
        await _host.InvokeMessageAndWaitAsync(new ReadMartenPoster(id));

        MartenPosterActor.Read[id].ShouldBe(["Hamlet, "]);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("marten-poster")]
public class MartenPosterActor : EventSourcedActor
{
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> Read = new();

    private static readonly ConcurrentDictionary<Guid, bool> _failed = new();

    public Guid Id { get; set; }
    public string Title { get; set; } = "";

    // A mistake on purpose: set by a handler, not by an Apply method
    public string Scribble { get; set; } = "";

    public static MartenPosterPrinted Start(PrintMartenPoster command) => new(command.Id, command.Title);

    public MartenPosterScribbled Handle(ScribbleMartenPoster command)
    {
        Scribble = command.Text;
        return new MartenPosterScribbled(command.Text);
    }

    public MartenPosterRead Handle(ReadMartenPoster command)
    {
        Read.GetOrAdd(command.Id, _ => new ConcurrentQueue<string>()).Enqueue($"{Title}, {Scribble}");
        if (command.FailOnce is { } key && _failed.TryAdd(key, true)) throw new MartenPosterException();
        return new MartenPosterRead();
    }

    public void Apply(MartenPosterPrinted e)
    {
        Id = e.Id;
        Title = e.Title;
    }

    // The mistake: the handler kept the text, and this does not
    public void Apply(MartenPosterScribbled e)
    {
    }

    public void Apply(MartenPosterRead e)
    {
    }
}

public record PrintMartenPoster(Guid Id, string Title);

public record ScribbleMartenPoster(Guid Id, string Text);

public record ReadMartenPoster(Guid Id, Guid? FailOnce = null);

public class MartenPosterException : Exception;

public record MartenPosterPrinted(Guid Id, string Title);

public record MartenPosterScribbled(string Text);

public record MartenPosterRead;
