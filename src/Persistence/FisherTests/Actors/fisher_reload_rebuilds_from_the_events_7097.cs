using System.Collections.Concurrent;
using JasperFx.Core;
using JasperFx.Resources;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Wolverine;
using Wolverine.Actors;
using Wolverine.Attributes;
using Wolverine.Tracking;

namespace FisherTests.Actors;

// GH-7097. ReloadOnEveryMessage rebuilds an event-sourced actor from its events, not from the inline snapshot: the
// snapshot can hold a member a handler set without an event, which is the mistake the switch is there to catch
public class fisher_reload_rebuilds_from_the_events_7097 : IAsyncLifetime
{
    private IHost _host = null!;
    private FisherTestDatabase? _database;

    public async ValueTask InitializeAsync()
    {
        _host = await Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.Discovery.DisableConventionalDiscovery().IncludeType<FisherPosterActor>();
                _database = FisherActorHost.Configure(opts, "fisher_7097", "posters", 2,
                    actors => actors.ReloadOnEveryMessage = true);
            }).StartAsync();

        await _host.ResetResourceState();
    }

    public async ValueTask DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
        _database?.Dispose();
    }

    private Task<ITrackedSession> sendAsync(object message) => _host.TrackActivity().IncludeExternalTransports()
        .Timeout(30.Seconds()).SendMessageAndWaitAsync(message);

    [Fact]
    public async Task a_member_set_without_an_event_is_lost_by_the_next_message()
    {
        var id = Guid.NewGuid();
        await sendAsync(new PrintFisherPoster(id, "Hamlet"));
        await sendAsync(new ScribbleFisherPoster(id, "sold out"));
        await sendAsync(new ReadFisherPoster(id));
        await sendAsync(new ReadFisherPoster(id));

        // The title came from an event, and the scribble did not
        FisherPosterActor.Read[id].ShouldBe(["Hamlet, ", "Hamlet, "]);
    }
}

// Ignored by conventional discovery so the other hosts in this assembly, which do not use actors, start
[WolverineIgnore]
[Actor("fisher-poster")]
public class FisherPosterActor : EventSourcedActor
{
    public static readonly ConcurrentDictionary<Guid, ConcurrentQueue<string>> Read = new();

    public Guid Id { get; set; }
    public string Title { get; set; } = "";

    // A mistake on purpose: set by a handler, not by an Apply method
    public string Scribble { get; set; } = "";

    public static FisherPosterPrinted Start(PrintFisherPoster command) => new(command.Id, command.Title);

    public FisherPosterScribbled Handle(ScribbleFisherPoster command)
    {
        Scribble = command.Text;
        return new FisherPosterScribbled(command.Text);
    }

    public FisherPosterRead Handle(ReadFisherPoster command)
    {
        Read.GetOrAdd(command.Id, _ => new ConcurrentQueue<string>()).Enqueue($"{Title}, {Scribble}");
        return new FisherPosterRead();
    }

    public void Apply(FisherPosterPrinted e)
    {
        Id = e.Id;
        Title = e.Title;
    }

    // The mistake: the handler kept the text, and this does not
    public void Apply(FisherPosterScribbled e)
    {
    }

    public void Apply(FisherPosterRead e)
    {
    }
}

public record PrintFisherPoster(Guid Id, string Title);

public record ScribbleFisherPoster(Guid Id, string Text);

public record ReadFisherPoster(Guid Id);

public record FisherPosterPrinted(Guid Id, string Title);

public record FisherPosterScribbled(string Text);

public record FisherPosterRead;
